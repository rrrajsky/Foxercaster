namespace downloader
{
    using System.Globalization;
    using System.Net;
    using System.Net.Http.Headers;
    using System.Text;
    using System.Text.Json;

    internal static class Program
    {
        private const double Latitude = 50.0755;
        private const double Longitude = 14.4378;
        private const string TimeZone = "Europe/Prague";
        private const string Model = "era5";
        private const string CsvFile = "weather_data.csv";
        private const int UpdateOverlapDays = 14;
        private const int RequestChunkDays = 365;
        private static readonly DateOnly DefaultStartDate = new(2010, 1, 1);
        private static readonly string[] ExpectedHeader =
        [
            "date",
        "avg_temp",
        "avg_dew_point",
        "max_wind_speed",
        "avg_humidity",
        "day_length",
        "prec",
        "max_temp",
        "min_temp"
        ];

        private static readonly HttpClient Http = CreateHttpClient();

        public static async Task<int> Main(string[] args)
        {
            try
            {
                if (args.Contains("--help", StringComparer.OrdinalIgnoreCase) ||
                    args.Contains("-h", StringComparer.OrdinalIgnoreCase))
                {
                    PrintHelp();
                    return 0;
                }

                var options = ParseArguments(args);
                DateOnly todayInLocalTime = DateOnly.FromDateTime(DateTime.Now);

                // ERA5 is updated daily, with an approximate five-day publication delay.
                DateOnly latestAvailableDate = todayInLocalTime.AddDays(-5);
                DateOnly requestedStartDate = options.StartDate ?? DefaultStartDate;

                Console.WriteLine("==========================================");
                Console.WriteLine(" Foxercaster Downloader - ERA5 / Prague");
                Console.WriteLine("==========================================");
                Console.WriteLine($"Location: Prague ({Latitude}, {Longitude})");
                Console.WriteLine($"Model:    {Model.ToUpperInvariant()} (consistent reanalysis)");
                Console.WriteLine($"CSV:      {Path.GetFullPath(CsvFile)}");
                Console.WriteLine($"Latest target ERA5 date (approx. 5-7 day delay): {latestAvailableDate:yyyy-MM-dd}");
                Console.WriteLine();

                var records = new SortedDictionary<DateOnly, WeatherRecord>();
                bool hasExistingFile = File.Exists(CsvFile);

                if (hasExistingFile && !options.FullDownload)
                {
                    string? header = ReadHeader(CsvFile);
                    string expectedHeader = string.Join(',', ExpectedHeader);

                    if (!string.Equals(header, expectedHeader, StringComparison.OrdinalIgnoreCase))
                    {
                        string backupPath = CreateBackup(CsvFile);
                        Console.WriteLine("Existing CSV uses a different schema/source.");
                        Console.WriteLine($"Previous file backed up to: {backupPath}");
                        Console.WriteLine("A fresh ERA5 dataset will be created; old and new sources will not be mixed.");
                    }
                    else
                    {
                        records = ReadExistingCsv(CsvFile);
                        Console.WriteLine($"Loaded {records.Count:N0} existing ERA5 records.");
                    }
                }
                else if (hasExistingFile && options.FullDownload)
                {
                    string backupPath = CreateBackup(CsvFile);
                    Console.WriteLine($"Full download requested. Existing CSV backed up to: {backupPath}");
                }

                DateOnly startDate;
                if (records.Count > 0 && !options.FullDownload)
                {
                    DateOnly latestStoredDate = records.Keys.Max();
                    startDate = latestStoredDate.AddDays(-UpdateOverlapDays);
                    if (startDate < requestedStartDate)
                        startDate = requestedStartDate;

                    Console.WriteLine($"Latest stored date: {latestStoredDate:yyyy-MM-dd}");
                    Console.WriteLine($"Refreshing overlap from: {startDate:yyyy-MM-dd}");
                }
                else
                {
                    startDate = requestedStartDate;
                    Console.WriteLine($"Downloading historical data from: {startDate:yyyy-MM-dd}");
                }

                if (startDate > latestAvailableDate)
                {
                    Console.WriteLine("The local CSV is already up to date. No API request is needed.");
                    return 0;
                }

                int downloadedRows = 0;
                DateOnly chunkStart = startDate;

                while (chunkStart <= latestAvailableDate)
                {
                    DateOnly chunkEnd = chunkStart.AddDays(RequestChunkDays - 1);
                    if (chunkEnd > latestAvailableDate)
                        chunkEnd = latestAvailableDate;

                    Console.WriteLine($"Requesting {chunkStart:yyyy-MM-dd} to {chunkEnd:yyyy-MM-dd} ...");
                    List<WeatherRecord> chunk = await DownloadChunkAsync(chunkStart, chunkEnd);

                    foreach (WeatherRecord record in chunk)
                    {
                        records[record.Date] = record;
                        downloadedRows++;
                    }

                    Console.WriteLine($"  Received {chunk.Count:N0} daily records.");
                    chunkStart = chunkEnd.AddDays(1);
                }

                if (records.Count == 0)
                    throw new InvalidOperationException("The API returned no usable daily records.");

                ValidateContinuousSeries(records);
                WriteCsvAtomically(CsvFile, records.Values);

                Console.WriteLine();
                Console.WriteLine("Download and save completed successfully.");
                Console.WriteLine($"New/updated records: {downloadedRows:N0}");
                Console.WriteLine($"Total records:       {records.Count:N0}");
                Console.WriteLine($"First date:          {records.Keys.Min():yyyy-MM-dd}");
                Console.WriteLine($"Last date:           {records.Keys.Max():yyyy-MM-dd}");
                Console.WriteLine($"Saved to:            {Path.GetFullPath(CsvFile)}");
                Console.WriteLine();
                Console.WriteLine("CSV columns: " + string.Join(", ", ExpectedHeader));
                Console.WriteLine("Data source: Open-Meteo Historical Weather API, ERA5.");
                Console.WriteLine("Please retain Open-Meteo attribution (CC BY 4.0) when redistributing the data.");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine("Downloader failed:");
                Console.Error.WriteLine(ex.Message);
                Console.Error.WriteLine("Your previous CSV is not replaced unless the complete download succeeds.");
                return 1;
            }
        }

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient
            {
                Timeout = TimeSpan.FromMinutes(3)
            };
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("FoxercasterDownloader", "2.1"));
            return client;
        }

        private static DownloadOptions ParseArguments(string[] args)
        {
            DateOnly? startDate = null;
            bool fullDownload = false;

            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--full", StringComparison.OrdinalIgnoreCase))
                {
                    fullDownload = true;
                }
                else if (string.Equals(args[i], "--start", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 >= args.Length)
                        throw new ArgumentException("Missing date after --start. Use --start yyyy-MM-dd.");

                    if (!DateOnly.TryParseExact(args[++i], "yyyy-MM-dd", CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out DateOnly parsedDate))
                        throw new ArgumentException("Invalid --start date. Use yyyy-MM-dd, for example 2010-01-01.");

                    startDate = parsedDate;
                }
                else
                {
                    throw new ArgumentException($"Unknown argument: {args[i]}. Use --help for usage.");
                }
            }

            return new DownloadOptions(startDate, fullDownload);
        }

        private static async Task<List<WeatherRecord>> DownloadChunkAsync(DateOnly startDate, DateOnly endDate)
        {
            string dailyVariables = string.Join(',', new[]
            {
            "temperature_2m_mean",
            "dew_point_2m_mean",
            "wind_speed_10m_max",
            "relative_humidity_2m_mean",
            "daylight_duration",
            "precipitation_sum",
            "temperature_2m_max",
            "temperature_2m_min"
        });

            string url =
                "https://archive-api.open-meteo.com/v1/archive" +
                $"?latitude={Latitude.ToString(CultureInfo.InvariantCulture)}" +
                $"&longitude={Longitude.ToString(CultureInfo.InvariantCulture)}" +
                $"&start_date={startDate:yyyy-MM-dd}" +
                $"&end_date={endDate:yyyy-MM-dd}" +
                $"&daily={Uri.EscapeDataString(dailyVariables)}" +
                $"&timezone={Uri.EscapeDataString(TimeZone)}" +
                "&temperature_unit=celsius" +
                "&wind_speed_unit=kmh" +
                "&precipitation_unit=mm" +
                $"&models={Model}";

            const int maxAttempts = 4;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    using HttpResponseMessage response = await Http.GetAsync(url);
                    string responseBody = await response.Content.ReadAsStringAsync();

                    if (response.IsSuccessStatusCode)
                        return ParseApiResponse(responseBody);

                    bool retryable = response.StatusCode == HttpStatusCode.TooManyRequests ||
                                     (int)response.StatusCode >= 500;

                    if (!retryable || attempt == maxAttempts)
                    {
                        throw new HttpRequestException(
                            $"Open-Meteo returned {(int)response.StatusCode} ({response.ReasonPhrase}). " +
                            $"Response: {responseBody}");
                    }

                    TimeSpan delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(attempt * 3);
                    Console.WriteLine($"  API temporarily unavailable; retrying in {delay.TotalSeconds:0} seconds...");
                    await Task.Delay(delay);
                }
                catch (TaskCanceledException) when (attempt < maxAttempts)
                {
                    Console.WriteLine("  Request timed out; retrying...");
                    await Task.Delay(TimeSpan.FromSeconds(attempt * 3));
                }
                catch (HttpRequestException) when (attempt < maxAttempts)
                {
                    Console.WriteLine("  Network/API error; retrying...");
                    await Task.Delay(TimeSpan.FromSeconds(attempt * 3));
                }
            }

            throw new HttpRequestException("Open-Meteo request failed after several attempts.");
        }

        private static List<WeatherRecord> ParseApiResponse(string json)
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;

            if (root.TryGetProperty("error", out JsonElement errorElement) &&
                errorElement.ValueKind == JsonValueKind.True)
            {
                string reason = root.TryGetProperty("reason", out JsonElement reasonElement)
                    ? reasonElement.GetString() ?? "Unknown API error"
                    : "Unknown API error";
                throw new InvalidOperationException("Open-Meteo API error: " + reason);
            }

            if (!root.TryGetProperty("daily", out JsonElement daily))
                throw new InvalidOperationException("Open-Meteo response does not contain a 'daily' section.");

            JsonElement dates = daily.GetProperty("time");
            var valueFields = new (string Name, JsonElement Values)[]
            {
            ("temperature_2m_mean", daily.GetProperty("temperature_2m_mean")),
            ("dew_point_2m_mean", daily.GetProperty("dew_point_2m_mean")),
            ("wind_speed_10m_max", daily.GetProperty("wind_speed_10m_max")),
            ("relative_humidity_2m_mean", daily.GetProperty("relative_humidity_2m_mean")),
            ("daylight_duration", daily.GetProperty("daylight_duration")),
            ("precipitation_sum", daily.GetProperty("precipitation_sum")),
            ("temperature_2m_max", daily.GetProperty("temperature_2m_max")),
            ("temperature_2m_min", daily.GetProperty("temperature_2m_min"))
            };

            int count = dates.GetArrayLength();
            foreach ((string name, JsonElement values) in valueFields)
            {
                if (values.GetArrayLength() != count)
                    throw new InvalidOperationException(
                        $"API field '{name}' contains {values.GetArrayLength()} values, but the date array contains {count}.");
            }

            // ERA5 data is generally published with a 5-7 day delay. The API can include
            // the most recent date in its time array before all daily variables are ready.
            // Ignore only an incomplete tail. A missing value inside the series is still
            // treated as a data-integrity error.
            int lastCompleteIndex = -1;
            for (int i = 0; i < count; i++)
            {
                if (HasCompleteRow(valueFields, i))
                    lastCompleteIndex = i;
            }

            if (lastCompleteIndex < 0)
                throw new InvalidOperationException("The API response contains no complete daily weather records.");

            if (lastCompleteIndex < count - 1)
            {
                int skippedDays = count - lastCompleteIndex - 1;
                string lastCompleteDate = dates[lastCompleteIndex].GetString() ?? "unknown date";
                Console.WriteLine(
                    $"  ERA5 has not published complete values for the final {skippedDays} day(s); " +
                    $"using data through {lastCompleteDate}.");
            }

            var result = new List<WeatherRecord>(lastCompleteIndex + 1);
            for (int i = 0; i <= lastCompleteIndex; i++)
            {
                string dateText = dates[i].GetString() ??
                                  throw new InvalidOperationException($"Missing date at API row {i}.");
                if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out DateOnly date))
                    throw new InvalidOperationException($"Invalid date returned by API: {dateText}");

                string? missingField = GetFirstInvalidField(valueFields, i);
                if (missingField is not null)
                {
                    throw new InvalidOperationException(
                        $"Missing or invalid value in API field '{missingField}' on {date:yyyy-MM-dd} at row {i}. " +
                        "The missing value occurs before a later complete date, so it is not treated as an unpublished ERA5 tail. " +
                        "No CSV has been replaced.");
                }

                double avgTempValue = GetNumber(valueFields[0].Values, i, valueFields[0].Name);
                double dewPointValue = GetNumber(valueFields[1].Values, i, valueFields[1].Name);
                double maxWindValue = GetNumber(valueFields[2].Values, i, valueFields[2].Name);
                double humidityValue = GetNumber(valueFields[3].Values, i, valueFields[3].Name);
                double daylightValue = GetNumber(valueFields[4].Values, i, valueFields[4].Name) / 3600.0;
                double precipitationValue = GetNumber(valueFields[5].Values, i, valueFields[5].Name);
                double maxTempValue = GetNumber(valueFields[6].Values, i, valueFields[6].Name);
                double minTempValue = GetNumber(valueFields[7].Values, i, valueFields[7].Name);

                if (humidityValue is < 0 or > 100)
                    throw new InvalidOperationException($"Humidity outside 0-100% on {date:yyyy-MM-dd}: {humidityValue}.");
                if (precipitationValue < 0 || daylightValue < 0 || maxWindValue < 0)
                    throw new InvalidOperationException($"Negative weather value returned for {date:yyyy-MM-dd}.");
                if (minTempValue > avgTempValue || avgTempValue > maxTempValue)
                    throw new InvalidOperationException($"Temperature consistency check failed for {date:yyyy-MM-dd}.");

                result.Add(new WeatherRecord(
                    date,
                    avgTempValue,
                    dewPointValue,
                    maxWindValue,
                    humidityValue,
                    daylightValue,
                    precipitationValue,
                    maxTempValue,
                    minTempValue));
            }

            if (result.Count == 0)
                throw new InvalidOperationException("The API returned an empty date range.");

            return result;
        }

        private static bool HasCompleteRow((string Name, JsonElement Values)[] fields, int index)
        {
            foreach (var field in fields)
            {
                if (!IsValidNumber(field.Values, index))
                    return false;
            }

            return true;
        }

        private static string? GetFirstInvalidField((string Name, JsonElement Values)[] fields, int index)
        {
            foreach (var field in fields)
            {
                if (!IsValidNumber(field.Values, index))
                    return field.Name;
            }

            return null;
        }

        private static bool IsValidNumber(JsonElement array, int index)
        {
            if (index < 0 || index >= array.GetArrayLength())
                return false;

            JsonElement item = array[index];
            return item.ValueKind == JsonValueKind.Number &&
                   item.TryGetDouble(out double value) &&
                   !double.IsNaN(value) &&
                   !double.IsInfinity(value);
        }

        private static double GetNumber(JsonElement array, int index, string fieldName)
        {
            if (!IsValidNumber(array, index) || !array[index].TryGetDouble(out double value))
                throw new InvalidOperationException(
                    $"Missing or invalid value in API field '{fieldName}' at row {index}.");

            return value;
        }

        private static string? ReadHeader(string path)
        {
            using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadLine()?.TrimStart('\uFEFF');
        }

        private static SortedDictionary<DateOnly, WeatherRecord> ReadExistingCsv(string path)
        {
            var records = new SortedDictionary<DateOnly, WeatherRecord>();
            using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            _ = reader.ReadLine(); // Header already verified.

            string? line;
            int lineNumber = 1;
            while ((line = reader.ReadLine()) is not null)
            {
                lineNumber++;
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                string[] cells = line.Split(',');
                if (cells.Length != ExpectedHeader.Length)
                    throw new FormatException($"CSV line {lineNumber} has {cells.Length} columns; expected {ExpectedHeader.Length}.");

                if (!DateOnly.TryParseExact(cells[0], "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out DateOnly date))
                    throw new FormatException($"Invalid date on CSV line {lineNumber}: {cells[0]}");

                double Number(int column) => double.Parse(cells[column], NumberStyles.Float, CultureInfo.InvariantCulture);

                records[date] = new WeatherRecord(
                    date,
                    Number(1), Number(2), Number(3), Number(4), Number(5), Number(6), Number(7), Number(8));
            }

            return records;
        }

        private static void ValidateContinuousSeries(SortedDictionary<DateOnly, WeatherRecord> records)
        {
            if (records.Count < 2)
                return;

            DateOnly previous = records.Keys.First();
            foreach (DateOnly current in records.Keys.Skip(1))
            {
                if (current != previous.AddDays(1))
                    throw new InvalidOperationException(
                        $"A gap was detected in the final dataset between {previous:yyyy-MM-dd} and {current:yyyy-MM-dd}. " +
                        "The CSV was not replaced.");
                previous = current;
            }
        }

        private static void WriteCsvAtomically(string path, IEnumerable<WeatherRecord> records)
        {
            string fullPath = Path.GetFullPath(path);
            string directory = Path.GetDirectoryName(fullPath)!;
            Directory.CreateDirectory(directory);
            string tempPath = Path.Combine(directory, $"weather_data_{Guid.NewGuid():N}.tmp");

            try
            {
                using (var writer = new StreamWriter(tempPath, false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)))
                {
                    writer.WriteLine(string.Join(',', ExpectedHeader));
                    foreach (WeatherRecord record in records)
                    {
                        writer.WriteLine(string.Join(',', new[]
                        {
                        record.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        Format(record.AvgTemp),
                        Format(record.AvgDewPoint),
                        Format(record.MaxWindSpeed),
                        Format(record.AvgHumidity),
                        Format(record.DayLength),
                        Format(record.Precipitation),
                        Format(record.MaxTemp),
                        Format(record.MinTemp)
                    }));
                    }
                }

                File.Move(tempPath, fullPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
        }

        private static string Format(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

        private static string CreateBackup(string path)
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
            string name = Path.GetFileNameWithoutExtension(path);
            string extension = Path.GetExtension(path);
            string backupPath = Path.Combine(directory,
                $"{name}_backup_{DateTime.Now:yyyyMMdd_HHmmss}{extension}");
            File.Copy(path, backupPath, overwrite: false);
            return backupPath;
        }

        private static void PrintHelp()
        {
            Console.WriteLine("Foxercaster Downloader - ERA5 / Prague");
            Console.WriteLine();
            Console.WriteLine("Usage:");
            Console.WriteLine("  dotnet run");
            Console.WriteLine("  dotnet run -- --start 2010-01-01");
            Console.WriteLine("  dotnet run -- --full");
            Console.WriteLine("  dotnet run -- --full --start 2015-01-01");
            Console.WriteLine();
            Console.WriteLine("Options:");
            Console.WriteLine("  --start yyyy-MM-dd  Start date for a new/full dataset (default: 2010-01-01)");
            Console.WriteLine("  --full               Back up and recreate the dataset from --start");
            Console.WriteLine("  --help               Show this help");
        }

        private sealed record DownloadOptions(DateOnly? StartDate, bool FullDownload);

        private sealed record WeatherRecord(
            DateOnly Date,
            double AvgTemp,
            double AvgDewPoint,
            double MaxWindSpeed,
            double AvgHumidity,
            double DayLength,
            double Precipitation,
            double MaxTemp,
            double MinTemp);
    }


}

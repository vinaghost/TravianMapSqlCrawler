using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using App.Entities;

using ConsoleTables;

using MySqlConnector;

using static App.DiscordWebhook;

namespace App
{
    internal static partial class Program
    {
        private static string _connectionString = null!;
        private static DiscordWebhook _discordWebhook = null!;

        // Usage: App <database connection string> <discord webhook url>
        private static async Task<int> Main(string[] args)
        {
            if (args.Length != 2 || string.IsNullOrWhiteSpace(args[0]) || !Uri.TryCreate(args[1], UriKind.Absolute, out _))
            {
                Log.Error("Usage: App <database connection string> <discord webhook url>");
                return 1;
            }

            _connectionString = args[0];
            _discordWebhook = new DiscordWebhook(args[1]);

            try
            {
                await Run();
            }
            catch (Exception ex)
            {
                Log.Fatal("An unhandled exception occured", ex);
                return 1;
            }

            return 0;
        }

        private static async Task Run()
        {
            var serverUrls = await GetServerUrls();

            var rawVillageRecords = await GetRawVillages(serverUrls);

            ConsoleTable
               .From(rawVillageRecords.Select(r => new { r.ServerUrl, r.ExecutionTime })
                   .Append(new
                   {
                       ServerUrl = $"Total [{rawVillageRecords.Length}]",
                       ExecutionTime = rawVillageRecords.Select(x => x.ExecutionTime).Aggregate(TimeSpan.Zero, (total, next) => total.Add(next)),
                   }))
               .Configure(o => o.NumberAlignment = Alignment.Right)
               .Write(Format.Minimal);

            var serverRecords = await UpdateServerRecords(rawVillageRecords);

            ConsoleTable
               .From(serverRecords.OrderByDescending(x => x.Server.PlayerCount).Select(r => new { r.Server.Url, r.Server.VillageCount, r.Server.PlayerCount, r.Server.AllianceCount, r.Runtime })
                   .Append(new
                   {
                       Url = $"Total [{serverRecords.Length}]",
                       VillageCount = 0,
                       PlayerCount = 0,
                       AllianceCount = 0,
                       Runtime = serverRecords.Select(x => x.Runtime).Aggregate(TimeSpan.Zero, (total, next) => total.Add(next)),
                   }))
               .Configure(o => o.NumberAlignment = Alignment.Right)
               .Write(Format.Minimal);

            var serversGroupedByRegion = serverRecords
                .OrderByDescending(x => x.Server.PlayerCount)
                .GroupBy(x => x.Server.Url.Split('.').TakeLast(3).First()) // Group by region (last part of the URL)
                .ToDictionary(
                    group => group.Key,
                    group => group.Select(x => new
                    {
                        Server = x.Server.Url.Replace(".travian.com", ""),
                        PlayerCount = x.Server.PlayerCount.ToString("N0", System.Globalization.CultureInfo.InvariantCulture),
                        VillageCount = x.Server.VillageCount.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)
                    })
                    .ToList()
                );

            var singleServerGroups = serversGroupedByRegion.Where(x => x.Value.Count == 1).SelectMany(x => x.Value).ToList();
            var multiServerGroups = serversGroupedByRegion.Where(x => x.Value.Count > 1).ToDictionary(x => x.Key, x => x.Value);

            var embeds = new List<object>();

            embeds.AddRange(multiServerGroups
                .OrderByDescending(x => x.Value.Count)
                .Select(regionGroup =>
                {
                    var sortedServers = regionGroup.Value.OrderByDescending(x => int.Parse(x.PlayerCount, System.Globalization.NumberStyles.AllowThousands)).ToList();
                    return Embed(
                        $"Region {regionGroup.Key} has {sortedServers.Count} servers.",
                        null,
                        Field("Server", sortedServers.Select(x => x.Server)),
                        Field("Player count", sortedServers.Select(x => x.PlayerCount)),
                        Field("Village count", sortedServers.Select(x => x.VillageCount)));
                }));

            if (singleServerGroups.Count > 0)
            {
                var sortedServers = singleServerGroups.OrderByDescending(x => int.Parse(x.PlayerCount, System.Globalization.NumberStyles.AllowThousands)).ToList();
                embeds.Add(Embed(
                    $"Region server has {sortedServers.Count} servers.",
                    null,
                    Field("Server", sortedServers.Select(x => x.Server)),
                    Field("Player count", sortedServers.Select(x => x.PlayerCount)),
                    Field("Village count", sortedServers.Select(x => x.VillageCount))));
            }

            await _discordWebhook.SendAsync($"{serverRecords.Length} servers updated at <t:{new DateTimeOffset(DateTime.Now).ToUnixTimeSeconds()}:f>", embeds);

            await UpdateServerList([.. serverRecords.Select(x => x.Server)]);
        }

        private static async Task<Response[]> UpdateServerRecords(RawVillageRecord[] rawVillageRecords)
        {
            var updateRecordService = new UpdateRecordService(_connectionString);

            using var semaphore = new SemaphoreSlim(10);
            var tasks = rawVillageRecords
                .Where(x => x.RawVillages.Count > 0)
                .Select(record => Task.Run<Response?>(async () =>
                {
                    await semaphore.WaitAsync();
                    try
                    {
                        var serverRecord = await updateRecordService.Update(record.ServerUrl, record.RawVillages);
                        return serverRecord;
                    }
                    catch (Exception ex)
                    {
                        // Left out of the results so a failed server is not stored as updated
                        Log.Error($"Error while updating database for server {record.ServerUrl}", ex);
                        return null;
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }))
                .ToArray();
            var sw = Stopwatch.StartNew();
            var records = await Task.WhenAll(tasks);
            sw.Stop();
            Log.Information($"Runtime for update map SQLs to database: {sw.ElapsedMilliseconds / 1000 / 60}m {(sw.ElapsedMilliseconds / 1000) % 60}s");
            return [.. records.OfType<Response>()];
        }

        public record struct RawVillageRecord(string ServerUrl, List<RawVillage> RawVillages, TimeSpan ExecutionTime);

        private static async Task<RawVillageRecord[]> GetRawVillages(List<string> serverUrls)
        {
            using var semaphore = new SemaphoreSlim(10);

            var tasks = serverUrls.Select(serverUrl => Task.Run(async () =>
            {
                await semaphore.WaitAsync();
                try
                {
                    var sw = Stopwatch.StartNew();
                    var mapStream = await GetMapSql(serverUrl) ?? throw new Exception($"Map SQL not found for server {serverUrl}");
                    var rawVillages = await GetRawVillages(mapStream);
                    sw.Stop();
                    return new RawVillageRecord(serverUrl, rawVillages, sw.Elapsed);
                }
                catch (Exception ex)
                {
                    Log.Error($"Error while processing map SQL for server {serverUrl}", ex);
                    return default;
                }
                finally
                {
                    semaphore.Release();
                }
            })).ToArray();

            var mainSw = Stopwatch.StartNew();
            var rawVillageRecords = await Task.WhenAll(tasks);
            mainSw.Stop();
            Log.Information($"Runtime for fetching & parsing map SQLs: {mainSw.ElapsedMilliseconds / 1000 / 60}m {(mainSw.ElapsedMilliseconds / 1000) % 60}s");
            return [.. rawVillageRecords.Where(x => x != default)];
        }

        [JsonSerializable(typeof(TravianResponse))]
        public partial class TravianResponseJsonContext : JsonSerializerContext
        {
        }

        public class TravianResponse
        {
            [JsonPropertyName("items")]
            public required Dictionary<string, ServerInfo> Items { get; set; }
        }

        public class ServerInfo
        {
            [JsonPropertyName("id")]
            public required string Id { get; set; }

            [JsonPropertyName("name")]
            public required string Name { get; set; }

            [JsonPropertyName("state")]
            public required int State { get; set; }

            [JsonPropertyName("url")]
            public required string Url { get; set; }
        }

        private static async Task<List<string>> GetServerUrls()
        {
            using var httpClient = new HttpClient();
            string html = await httpClient.GetStringAsync("https://status.travian.com/");

            int start = html.IndexOf("id=\"__GW_DATA__\"", StringComparison.Ordinal);
            if (start == -1 || (start = html.IndexOf('>', start)) == -1) return [];

            int end = html.IndexOf("</script>", ++start, StringComparison.OrdinalIgnoreCase);
            if (end == -1) return [];

            var result = JsonSerializer.Deserialize(
                html.AsSpan(start, end - start),
                TravianResponseJsonContext.Default.TravianResponse);

            if (result?.Items is null) return [];

            var rows = new List<string>(result.Items.Count);
            foreach (var kvp in result.Items)
            {
                if (Uri.TryCreate(kvp.Value.Url, UriKind.Absolute, out var uri))
                {
                    rows.Add(uri.Host);
                }
            }

            return rows;
        }

        private static async Task<StreamReader?> GetMapSql(string serverUrl)
        {
            using var httpClient = new HttpClient();
            const string UrlMapSqlTemplate = "https://{0}/map.sql";

            var mapUrl = string.Format(UrlMapSqlTemplate, serverUrl);

            try
            {
                var response = await httpClient.GetAsync(mapUrl);
                response.EnsureSuccessStatusCode();
                var streamReader = new StreamReader(response.Content.ReadAsStream());
                return streamReader;
            }
            catch (System.Net.Sockets.SocketException ex)
            {
                if (ex.Message.Contains("Name or service not known"))
                {
                    return null;
                }
                throw;
            }
        }

        private static async Task<List<RawVillage>> GetRawVillages(StreamReader mapStream)
        {
            var villages = new List<RawVillage>();
            string? line;
            while ((line = await mapStream.ReadLineAsync()) is not null)
            {
                var village = GetVillage(line);
                if (village is not null)
                {
                    villages.Add(village);
                }
            }
            return villages;
        }

        private static RawVillage? GetVillage(string line)
        {
            if (string.IsNullOrEmpty(line)) return null;

            // Regex pattern to match the VALUES section of the SQL INSERT statement
            var regex = MapSqlRegex();

            var match = regex.Match(line);
            if (!match.Success) return null;

            // Extract fields from the regex match
            var mapId = int.Parse(match.Groups["mapId"].Value);
            var x = int.Parse(match.Groups["x"].Value);
            var y = int.Parse(match.Groups["y"].Value);
            var tribe = int.Parse(match.Groups["tribe"].Value);
            var villageId = int.Parse(match.Groups["villageId"].Value);
            var villageName = match.Groups["villageName"].Value;
            var playerId = int.Parse(match.Groups["playerId"].Value);
            var playerName = match.Groups["playerName"].Value;
            var allianceId = int.Parse(match.Groups["allianceId"].Value);
            var allianceName = match.Groups["allianceName"].Value;
            var population = int.Parse(match.Groups["population"].Value);
            var region = match.Groups["region"].Value == "NULL" ? string.Empty : match.Groups["region"].Value.Trim('\'');
            var isCapital = match.Groups["isCapital"].Value.Equals("TRUE", StringComparison.OrdinalIgnoreCase);
            var isCity = match.Groups["isCity"].Value.Equals("TRUE", StringComparison.OrdinalIgnoreCase);
            var isHarbor = match.Groups["isHarbor"].Value.Equals("TRUE", StringComparison.OrdinalIgnoreCase);
            var victoryPoints = match.Groups["victoryPoints"].Value == "NULL" ? 0 : int.Parse(match.Groups["victoryPoints"].Value);

            return new RawVillage(mapId, x, y, tribe, villageId, villageName, playerId, playerName, allianceId, allianceName, population, region, isCapital, isCity, isHarbor, victoryPoints);
        }

        [GeneratedRegex(@"VALUES\s*\((?<mapId>-?\d+),(?<x>-?\d+),(?<y>-?\d+),(?<tribe>\d+),(?<villageId>\d+),'(?<villageName>[^']*)',(?<playerId>\d+),'(?<playerName>[^']*)',(?<allianceId>\d+),'(?<allianceName>[^']*)',(?<population>\d+),(?<region>NULL|'[^']*'),(?<isCapital>TRUE|FALSE),(?<isCity>NULL|TRUE|FALSE),(?<isHarbor>NULL|TRUE|FALSE),(?<victoryPoints>NULL|-?\d+)\);", RegexOptions.IgnoreCase, "en-IO")]
        private static partial Regex MapSqlRegex();

        private static async Task UpdateServerList(List<Server> servers)
        {
            await using var connection = new MySqlConnection($"{_connectionString}AllowLoadLocalInfile=true;AllowUserVariables=True;");
            await connection.OpenAsync();

            const string databaseName = "Servers";
            var databaseCommandScript = $"CREATE DATABASE IF NOT EXISTS `{databaseName}`;";

            using (var command = new MySqlCommand(databaseCommandScript, connection))
            {
                await command.ExecuteNonQueryAsync();
            }
            await connection.ChangeDatabaseAsync(databaseName);

            var createTableScript = $@"CREATE TABLE IF NOT EXISTS `Servers` (
                `Id` INT NOT NULL AUTO_INCREMENT,
                `Url` VARCHAR(255) NOT NULL DEFAULT '',
                `AllianceCount` INT NOT NULL,
                `PlayerCount` INT NOT NULL,
                `VillageCount` INT NOT NULL,
                `LastUpdate` DATETIME NOT NULL,
                PRIMARY KEY (`Id`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;";

            using (var createTableCommand = new MySqlCommand(createTableScript, connection))
            {
                await createTableCommand.ExecuteNonQueryAsync();
            }

            var oldServers = new List<Server>();
            var selectServersScript = "SELECT * FROM `Servers`;";
            using (var selectCommand = new MySqlCommand(selectServersScript, connection))
            {
                using var reader = await selectCommand.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var id = reader.GetInt32("Id");
                    var url = reader.GetString("Url");
                    var allianceCount = reader.GetInt32("AllianceCount");
                    var playerCount = reader.GetInt32("PlayerCount");
                    var villageCount = reader.GetInt32("VillageCount");
                    var lastUpdate = reader.GetDateTime("LastUpdate");
                    oldServers.Add(new Server
                    {
                        Id = id,
                        Url = url,
                        AllianceCount = allianceCount,
                        PlayerCount = playerCount,
                        VillageCount = villageCount,
                        LastUpdate = lastUpdate
                    });
                }
            }
            var timeoutServers = new List<string>();

            using var transaction = await connection.BeginTransactionAsync();
            try
            {
                var updates = new List<Server>();
                var inserts = new List<Server>();

                foreach (var server in servers)
                {
                    var oldServer = oldServers.FirstOrDefault(x => x.Url == server.Url);
                    if (oldServer != null)
                    {
                        server.Id = oldServer.Id;
                        updates.Add(server);
                    }
                    else
                    {
                        inserts.Add(server);
                    }
                }

                // ====================================================================
                // EXECUTE BATCH UPDATES
                // ====================================================================
                if (updates.Count > 0)
                {
                    using var updateCmd = new MySqlCommand(@"
                UPDATE `Servers`
                SET `AllianceCount` = @AllianceCount,
                    `PlayerCount` = @PlayerCount,
                    `VillageCount` = @VillageCount,
                    `LastUpdate` = @LastUpdate
                WHERE `Id` = @Id;", connection, transaction);

                    updateCmd.Parameters.Add("@Id", MySqlDbType.Int32);
                    updateCmd.Parameters.Add("@AllianceCount", MySqlDbType.Int32);
                    updateCmd.Parameters.Add("@PlayerCount", MySqlDbType.Int32);
                    updateCmd.Parameters.Add("@VillageCount", MySqlDbType.Int32);
                    updateCmd.Parameters.Add("@LastUpdate", MySqlDbType.DateTime);
                    updateCmd.Prepare();

                    foreach (var server in updates)
                    {
                        updateCmd.Parameters["@Id"].Value = server.Id;
                        updateCmd.Parameters["@AllianceCount"].Value = server.AllianceCount;
                        updateCmd.Parameters["@PlayerCount"].Value = server.PlayerCount;
                        updateCmd.Parameters["@VillageCount"].Value = server.VillageCount;
                        updateCmd.Parameters["@LastUpdate"].Value = server.LastUpdate;
                        await updateCmd.ExecuteNonQueryAsync();
                    }
                }

                // ====================================================================
                // EXECUTE BATCH INSERTS
                // ====================================================================
                if (inserts.Count > 0)
                {
                    using var insertCmd = new MySqlCommand(@"
                INSERT INTO `Servers` (`Id`, `Url`, `AllianceCount`, `PlayerCount`, `VillageCount`, `LastUpdate`)
                VALUES (@Id, @Url, @AllianceCount, @PlayerCount, @VillageCount, @LastUpdate);", connection, transaction);

                    insertCmd.Parameters.Add("@Id", MySqlDbType.Int32);
                    insertCmd.Parameters.Add("@Url", MySqlDbType.VarChar, 255);
                    insertCmd.Parameters.Add("@AllianceCount", MySqlDbType.Int32);
                    insertCmd.Parameters.Add("@PlayerCount", MySqlDbType.Int32);
                    insertCmd.Parameters.Add("@VillageCount", MySqlDbType.Int32);
                    insertCmd.Parameters.Add("@LastUpdate", MySqlDbType.DateTime);
                    insertCmd.Prepare();

                    foreach (var server in inserts)
                    {
                        insertCmd.Parameters["@Id"].Value = server.Id;
                        insertCmd.Parameters["@Url"].Value = server.Url;
                        insertCmd.Parameters["@AllianceCount"].Value = server.AllianceCount;
                        insertCmd.Parameters["@PlayerCount"].Value = server.PlayerCount;
                        insertCmd.Parameters["@VillageCount"].Value = server.VillageCount;
                        insertCmd.Parameters["@LastUpdate"].Value = server.LastUpdate;
                        await insertCmd.ExecuteNonQueryAsync();
                    }
                }

                string selectTimeoutScript = "SELECT `Url` FROM `Servers` WHERE `LastUpdate` < DATE_SUB(NOW(), INTERVAL 7 DAY);";

                using (var selectTimeoutCmd = new MySqlCommand(selectTimeoutScript, connection, transaction))
                {
                    using var timeoutReader = await selectTimeoutCmd.ExecuteReaderAsync();
                    while (await timeoutReader.ReadAsync())
                    {
                        timeoutServers.Add(timeoutReader.GetString("Url"));
                    }
                }

                // ====================================================================
                // EXECUTE AGE-OUT DELETIONS
                // ====================================================================
                string deleteScript = "DELETE FROM `Servers` WHERE `LastUpdate` < DATE_SUB(NOW(), INTERVAL 7 DAY);";

                using (var deleteCmd = new MySqlCommand(deleteScript, connection, transaction))
                {
                    int deletedCount = await deleteCmd.ExecuteNonQueryAsync();
                    if (deletedCount > 0)
                    {
                        Log.Information($"Cleaned up {deletedCount} timed-out inactive servers from index.");
                    }
                }

                // Commit transaction blocks safely
                await transaction.CommitAsync();
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                Log.Error("Server sync process aborted.", ex);
                throw;
            }

            if (timeoutServers.Count > 0)
            {
                var dropScriptBuilder = new StringBuilder();
                foreach (var server in timeoutServers)
                {
                    dropScriptBuilder.AppendLine($"DROP DATABASE IF EXISTS `{server}`;");
                }

                using var dropCmd = new MySqlCommand(dropScriptBuilder.ToString(), connection);
                await dropCmd.ExecuteNonQueryAsync();

                Log.Information($"Successfully dropped {timeoutServers.Count} databases.");

                await _discordWebhook.SendAsync(null, [Embed($"Deleted {timeoutServers.Count} servers", "Server list", Field("Server url", timeoutServers))]);
            }
        }
    }
}
using System.Diagnostics;
using System.Reflection;
using System.Text;

using App.Entities;

using MySqlConnector;

namespace App
{
    public sealed record Response(Server Server, TimeSpan Runtime);

    public class UpdateRecordService(string connectionString)
    {
        private static readonly UTF8Encoding Utf8WithoutBom = new(encoderShouldEmitUTF8Identifier: false);
        private static readonly TimeSpan SlowStepThreshold = TimeSpan.FromSeconds(10);

        public async Task<Response> Update(string databaseName, List<RawVillage> rawVillages)
        {
            var sw = Stopwatch.StartNew();

            await using var connection = await CreateDatabaseIfNotExsits(databaseName);

            var villages = Villages(rawVillages);
            var players = Players(rawVillages);
            var alliances = Alliances(rawVillages);

            // Unique runtime identifier for the staging session tables
            string sessionSuffix = Guid.NewGuid().ToString("N")[..8];
            string stgAlliances = $"stg_alliances_{sessionSuffix}";
            string stgPlayers = $"stg_players_{sessionSuffix}";
            string stgVillages = $"stg_villages_{sessionSuffix}";

            // ====================================================================
            // STEP 1: CREATE TEMPORARY STAGING TABLES
            // LIKE copies the secondary indexes too. Staging only needs the primary key
            // for its joins, so the copied indexes are dropped to avoid maintaining them
            // on every bulk-loaded row. Index names must match CreateTables.sql.
            // ====================================================================
            using (var cmd = new MySqlCommand($@"
                CREATE TEMPORARY TABLE {stgAlliances} LIKE `Alliances`;
                CREATE TEMPORARY TABLE {stgPlayers} LIKE `Players`;
                CREATE TEMPORARY TABLE {stgVillages} LIKE `Villages`;
                ALTER TABLE {stgAlliances} DROP INDEX `IX_Alliances_Name`;
                ALTER TABLE {stgPlayers} DROP INDEX `IX_Players_Name_Active`, DROP INDEX `IX_Players_Alliances_Active`;
                ALTER TABLE {stgVillages} DROP INDEX `IX_Villages_Players_Active`, DROP INDEX `IX_Villages_Name_Active`, DROP INDEX `IX_Villages_PreviousPlayerId`;", connection))
            {
                await cmd.ExecuteNonQueryAsync();
            }

            // ====================================================================
            // STEP 2: BUILD STRING STREAM DATA BUFFERS
            // ====================================================================
            using var allianceStream = new MemoryStream();
            await using (var allianceWriter = new StreamWriter(allianceStream, Utf8WithoutBom, leaveOpen: true))
            {
                foreach (var a in alliances)
                {
                    await allianceWriter.WriteLineAsync($"{a.Id}\t{EscapeCsv(a.Name)}\t{a.PlayerCount}");
                }

                await allianceWriter.FlushAsync();
            }

            using var playerStream = new MemoryStream();
            await using (var playerWriter = new StreamWriter(playerStream, Utf8WithoutBom, leaveOpen: true))
            {
                foreach (var p in players)
                {
                    await playerWriter.WriteLineAsync($"{p.Id}\t{p.AllianceId}\t{EscapeCsv(p.Name)}\t{p.Population}\t{p.VillageCount}\t0"); // Always 0 initially in file dump
                }
                await playerWriter.FlushAsync();
            }

            using var villageStream = new MemoryStream();
            await using (var villageWriter = new StreamWriter(villageStream, Utf8WithoutBom, leaveOpen: true))
            {
                foreach (var v in villages)
                {
                    string prevPlayer = v.PreviousPlayerId.HasValue ? v.PreviousPlayerId.Value.ToString() : "\\N";
                    await villageWriter.WriteLineAsync($"{v.Id}\t{v.MapId}\t{v.PlayerId}\t{prevPlayer}\t{EscapeCsv(v.Name)}\t{v.X}\t{v.Y}\t{v.Tribe}\t{v.Population}\t{EscapeCsv(v.Region)}\t{ToString(v.IsCapital)}\t{ToString(v.IsCity)}\t{ToString(v.IsHarbor)}\t{v.VictoryPoints}\t0");
                }
            }

            // ====================================================================
            // STEP 3: NATIVE STREAM BULK LOAD INTO STAGING TABLES
            // ====================================================================
            await StreamLocalInfileAsync(connection, stgAlliances, allianceStream, ["Id", "Name", "PlayerCount"]);
            await StreamLocalInfileAsync(connection, stgPlayers, playerStream, ["Id", "AllianceId", "Name", "Population", "VillageCount", "IsDeleted"]);
            await StreamLocalInfileAsync(connection, stgVillages, villageStream, ["Id", "MapId", "PlayerId", "PreviousPlayerId", "Name", "X", "Y", "Tribe", "Population", "Region", "IsCapital", "IsCity", "IsHarbor", "VictoryPoints", "IsDestroyed"]);

            // ====================================================================
            // STEP 4: UPSERT INTO MAIN TABLES & AUTO-FLAG MISSING RECORDS
            // Each statement runs on its own so slow steps show up in the logs and
            // get their own timeout, all inside the same transaction.
            // ====================================================================
            using var transaction = await connection.BeginTransactionAsync();
            try
            {
                // A. Upsert Alliances (No modifications to deletion rules)
                await ExecuteStepAsync(connection, transaction, databaseName, "Upsert alliances", $@"
                    INSERT INTO `Alliances` (`Id`, `Name`, `PlayerCount`)
                    SELECT `Id`, `Name`, `PlayerCount` FROM {stgAlliances}
                    ON DUPLICATE KEY UPDATE `Name` = VALUES(`Name`), `PlayerCount` = VALUES(`PlayerCount`);");

                await ExecuteStepAsync(connection, transaction, databaseName, "Reset alliances missing from dump", $@"
                    UPDATE `Alliances` a
                    LEFT JOIN {stgAlliances} s ON a.`Id` = s.`Id`
                    SET a.`PlayerCount` = 0
                    WHERE s.`Id` IS NULL;");

                // B. Upsert Players (Reset active entities to IsDeleted=0)
                await ExecuteStepAsync(connection, transaction, databaseName, "Upsert players", $@"
                    INSERT INTO `Players` (`Id`, `AllianceId`, `Name`, `Population`, `VillageCount`, `IsDeleted`)
                    SELECT `Id`, `AllianceId`, `Name`, `Population`, `VillageCount`, 0 FROM {stgPlayers}
                    ON DUPLICATE KEY UPDATE `AllianceId` = VALUES(`AllianceId`), `Name` = VALUES(`Name`),
                                            `Population` = VALUES(`Population`), `VillageCount` = VALUES(`VillageCount`), `IsDeleted` = 0;");

                // C. Auto soft-delete players missing from today's dump file
                await ExecuteStepAsync(connection, transaction, databaseName, "Soft-delete missing players", $@"
                    UPDATE `Players` p
                    LEFT JOIN {stgPlayers} s ON p.`Id` = s.`Id`
                    SET p.`IsDeleted` = 1
                    WHERE s.`Id` IS NULL;");

                // D. Upsert Villages: insert new ones, then only touch rows that actually changed
                await ExecuteStepAsync(connection, transaction, databaseName, "Insert new villages", $@"
                    INSERT INTO `Villages` (
                        `Id`, `MapId`, `PlayerId`, `PreviousPlayerId`, `Name`, `X`, `Y`, `Tribe`,
                        `Population`, `Region`, `IsCapital`, `IsCity`, `IsHarbor`, `VictoryPoints`, `IsDestroyed`
                    )
                    SELECT
                        s.`Id`, s.`MapId`, s.`PlayerId`, s.`PreviousPlayerId`, s.`Name`, s.`X`, s.`Y`, s.`Tribe`,
                        s.`Population`, s.`Region`, s.`IsCapital`, s.`IsCity`, s.`IsHarbor`, s.`VictoryPoints`, 0
                    FROM {stgVillages} s
                    LEFT JOIN `Villages` v ON v.`Id` = s.`Id`
                    WHERE v.`Id` IS NULL;");

                // Conquer tracking: keep the previous owner when the owner changed.
                // Must run before the owner is overwritten by the next step.
                await ExecuteStepAsync(connection, transaction, databaseName, "Track previous village owners", $@"
                    UPDATE `Villages` v
                    JOIN {stgVillages} s ON v.`Id` = s.`Id`
                    SET v.`PreviousPlayerId` = v.`PlayerId`
                    WHERE v.`PlayerId` <> s.`PlayerId`;");

                await ExecuteStepAsync(connection, transaction, databaseName, "Update changed villages", $@"
                    UPDATE `Villages` v
                    JOIN {stgVillages} s ON v.`Id` = s.`Id`
                    SET v.`PlayerId` = s.`PlayerId`,
                        v.`Name` = s.`Name`,
                        v.`Population` = s.`Population`,
                        v.`IsCapital` = s.`IsCapital`,
                        v.`IsCity` = s.`IsCity`,
                        v.`IsHarbor` = s.`IsHarbor`,
                        v.`VictoryPoints` = s.`VictoryPoints`,
                        v.`IsDestroyed` = 0
                    WHERE v.`PlayerId` <> s.`PlayerId`
                       OR v.`Name` COLLATE utf8mb4_bin <> s.`Name` COLLATE utf8mb4_bin
                       OR v.`Population` <> s.`Population`
                       OR v.`IsCapital` <> s.`IsCapital`
                       OR v.`IsCity` <> s.`IsCity`
                       OR v.`IsHarbor` <> s.`IsHarbor`
                       OR v.`VictoryPoints` <> s.`VictoryPoints`
                       OR v.`IsDestroyed` <> 0;");

                // E. Auto soft-delete villages missing from today's dump file
                await ExecuteStepAsync(connection, transaction, databaseName, "Soft-delete missing villages", $@"
                    UPDATE `Villages` v
                    LEFT JOIN {stgVillages} s ON v.`Id` = s.`Id`
                    SET v.`IsDestroyed` = 1
                    WHERE s.`Id` IS NULL;");

                await ExecuteStepAsync(connection, transaction, databaseName, "Prepare snapshot dates", @"
                    SET @today = CURRENT_DATE();
                    SET @yesterday = DATE_SUB(@today, INTERVAL 1 DAY);
                    SET @already_run = (SELECT 1 FROM `PlayersHistory` WHERE `SnapshotDate` = @today LIMIT 1);");

                await ExecuteStepAsync(connection, transaction, databaseName, "Snapshot players", @"
                    INSERT INTO `PlayersHistory` (`PlayerId`, `SnapshotDate`, `AllianceId`, `ChangeAlliances`, `Population`, `ChangePopulation`)
                    SELECT p.`Id`, @today, p.`AllianceId`, IF(p.`AllianceId` <> IFNULL(ph_old.`AllianceId`, p.`AllianceId`), 1, 0), p.`Population`, (p.`Population` - IFNULL(ph_old.`Population`, p.`Population`))
                    FROM `Players` p
                    LEFT JOIN `PlayersHistory` ph_old ON ph_old.`PlayerId` = p.`Id` AND ph_old.`SnapshotDate` = @yesterday
                    WHERE @already_run IS NULL
                    ON DUPLICATE KEY UPDATE `AllianceId` = VALUES(`AllianceId`), `ChangeAlliances` = VALUES(`ChangeAlliances`), `Population` = VALUES(`Population`), `ChangePopulation` = VALUES(`ChangePopulation`);");

                // Joined through Villages so the lookup uses the (VillagesId, SnapshotDate) unique index
                // instead of scanning the whole history table by SnapshotDate.
                await ExecuteStepAsync(connection, transaction, databaseName, "Clear today's village snapshot", @"
                    DELETE vh
                    FROM `Villages` v
                    JOIN `VillagesHistory` vh ON vh.`VillagesId` = v.`Id` AND vh.`SnapshotDate` = @today
                    WHERE @already_run IS NULL;");

                await ExecuteStepAsync(connection, transaction, databaseName, "Snapshot villages", @"
                    INSERT INTO `VillagesHistory` (`VillagesId`, `MapId`, `PlayerId`, `SnapshotDate`, `Population`, `ChangePopulation`)
                    SELECT v.`Id`, v.`MapId`, v.`PlayerId`, @today, v.`Population`, (v.`Population` - IFNULL(vh_old.`Population`, v.`Population`))
                    FROM `Villages` v
                    LEFT JOIN `VillagesHistory` vh_old ON vh_old.`VillagesId` = v.`Id` AND vh_old.`SnapshotDate` = @yesterday
                    WHERE @already_run IS NULL
                      AND v.`IsDestroyed` = 0;");

                await ExecuteStepAsync(connection, transaction, databaseName, "Snapshot alliances", @"
                    INSERT INTO `AlliancesHistory` (`AllianceId`, `SnapshotDate`, `PlayerCount`, `ChangePlayerCount`)
                    SELECT a.`Id`, @today, a.`PlayerCount`, (a.`PlayerCount` - IFNULL(ah_old.`PlayerCount`, a.`PlayerCount`))
                    FROM `Alliances` a
                    LEFT JOIN `AlliancesHistory` ah_old ON ah_old.`AllianceId` = a.`Id` AND ah_old.`SnapshotDate` = @yesterday
                    WHERE @already_run IS NULL
                    ON DUPLICATE KEY UPDATE `PlayerCount` = VALUES(`PlayerCount`), `ChangePlayerCount` = VALUES(`ChangePlayerCount`);");

                await transaction.CommitAsync();
            }
            catch (Exception)
            {
                try
                {
                    await transaction.RollbackAsync();
                }
                catch (Exception rollbackEx)
                {
                    Log.Error($"Rollback failed after the database {databaseName} update error. The connection may be broken.", rollbackEx);
                }

                throw;
            }

            var server = new Server()
            {
                Url = databaseName,
                LastUpdate = DateTime.UtcNow,
            };

            var allianceCountQuery = "SELECT COUNT(1) FROM `Alliances` WHERE PlayerCount > 0;";
            using (var allianceCountCmd = new MySqlCommand(allianceCountQuery, connection))
            {
                var allianceCount = Convert.ToInt32(await allianceCountCmd.ExecuteScalarAsync());
                server.AllianceCount = allianceCount;
            }

            var playerCountQuery = "SELECT COUNT(1) FROM `Players` WHERE IsDeleted = 0;";
            using (var playerCountCmd = new MySqlCommand(playerCountQuery, connection))
            {
                var playerCount = Convert.ToInt32(await playerCountCmd.ExecuteScalarAsync());
                server.PlayerCount = playerCount;
            }

            var villageCountQuery = "SELECT COUNT(1) FROM `Villages` WHERE IsDestroyed = 0;";
            using (var villageCountCmd = new MySqlCommand(villageCountQuery, connection))
            {
                var villageCount = Convert.ToInt32(await villageCountCmd.ExecuteScalarAsync());
                server.VillageCount = villageCount;
            }
            sw.Stop();
            return new Response(server, sw.Elapsed);
        }

        private static async Task ExecuteStepAsync(MySqlConnection connection, MySqlTransaction transaction, string databaseName, string stepName, string sql)
        {
            var sw = Stopwatch.StartNew();
            using var command = new MySqlCommand(sql, connection, transaction)
            {
                CommandTimeout = 300, // 5-minute threshold per step
            };
            await command.ExecuteNonQueryAsync();
            if (sw.Elapsed >= SlowStepThreshold)
            {
                Log.Information($"Database {databaseName}: slow step '{stepName}' took {sw.Elapsed}");
            }
        }

        private async Task<MySqlConnection> CreateDatabaseIfNotExsits(string databaseName)
        {
            var connection = new MySqlConnection($"{connectionString}AllowLoadLocalInfile=true;AllowUserVariables=True;");
            await connection.OpenAsync();

            var databaseCommandScript = $"CREATE DATABASE IF NOT EXISTS `{databaseName}`;";

            using (var databaseCommand = new MySqlCommand(databaseCommandScript, connection))
            {
                await databaseCommand.ExecuteNonQueryAsync();
            }

            await connection.ChangeDatabaseAsync(databaseName);

            var createTableScript = GetSqlCreateTableScript();

            using (var createTableCommand = new MySqlCommand(createTableScript, connection))
            {
                await createTableCommand.ExecuteNonQueryAsync();
            }

            return connection;
        }

        private static string GetSqlCreateTableScript()
        {
            Assembly assembly = Assembly.GetExecutingAssembly();
            string resourceName = "App.Scripts.CreateTables.sql";

            using Stream stream = (assembly.GetManifestResourceStream(resourceName) ?? throw new FileNotFoundException($"Could not find the embedded resource: {resourceName}")) ?? throw new FileNotFoundException($"Could not find the embedded resource: {resourceName}");
            using StreamReader reader = new(stream);
            return reader.ReadToEnd();
        }

        private static async Task StreamLocalInfileAsync(MySqlConnection connection, string table, MemoryStream memoryStream, string[] columns)
        {
            memoryStream.Position = 0;
            var loader = new MySqlBulkLoader(connection)
            {
                TableName = table,
                FieldTerminator = "\t",
                LineTerminator = "\n",
                SourceStream = memoryStream,
            };

            loader.Columns.AddRange(columns);
            await loader.LoadAsync();
        }

        private static string EscapeCsv(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            return value.Replace("\t", " ").Replace("\n", " ").Replace("\r", " ");
        }

        private static string ToString(bool value) => value ? "1" : "0";

        private static List<Alliance> Alliances(List<RawVillage> rawVillages)
        {
            var alliances = rawVillages
                .GroupBy(x => x.AllianceId)
                .Select(x => new Alliance
                {
                    Id = x.Key,
                    Name = x.Select(x => x.AllianceName).First(),
                    PlayerCount = x.DistinctBy(x => x.PlayerId).Count(),
                })
                .ToList();
            return alliances;
        }

        private static List<Player> Players(List<RawVillage> rawVillages)
        {
            var players = rawVillages
                .GroupBy(x => x.PlayerId)
                .Select(x => new Player
                {
                    Id = x.Key,
                    Name = x.Select(x => x.PlayerName).First(),
                    AllianceId = x.Select(x => x.AllianceId).First(),
                    Population = x.Sum(x => x.Population),
                    VillageCount = x.Count(),
                })
                .ToList();
            return players;
        }

        private static List<Village> Villages(List<RawVillage> rawVillages)
        {
            var villages = rawVillages
                .Select(x => new Village
                {
                    Id = x.VillageId,
                    MapId = x.MapId,
                    Name = x.VillageName,
                    Tribe = x.Tribe,
                    X = x.X,
                    Y = x.Y,
                    PlayerId = x.PlayerId,
                    IsCapital = x.IsCapital,
                    IsCity = x.IsCity,
                    IsHarbor = x.IsHarbor,
                    Population = x.Population,
                    Region = x.Region,
                    VictoryPoints = x.VictoryPoints
                })
                .ToList();
            return villages;
        }
    }
}
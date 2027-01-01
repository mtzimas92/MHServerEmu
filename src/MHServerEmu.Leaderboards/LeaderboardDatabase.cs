using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using Gazillion;
using MHServerEmu.Core.Collections;
using MHServerEmu.Core.Config;
using MHServerEmu.Core.Helpers;
using MHServerEmu.Core.Logging;
using MHServerEmu.Core.Memory;
using MHServerEmu.Core.Network;
using MHServerEmu.Core.System.Time;
using MHServerEmu.DatabaseAccess;
using MHServerEmu.DatabaseAccess.Models.Leaderboards;
using MHServerEmu.DatabaseAccess.SQLite;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.GameData.Prototypes;

namespace MHServerEmu.Leaderboards
{   
    /// <summary>
    /// A singleton that manages runtime leaderboard data.
    /// </summary>
    public class LeaderboardDatabase
    {
        private const ulong UpdateTimeIntervalMS = 30 * 1000;   // 30 seconds

        private static readonly Logger Logger = LogManager.CreateLogger();
        private static readonly string LeaderboardsDirectory = Path.Combine(FileHelper.DataDirectory, "Leaderboards");

        private readonly object _leaderboardLock = new();

        private readonly Dictionary<PrototypeGuid, Leaderboard> _leaderboards = new();
        private readonly Dictionary<PrototypeGuid, Leaderboard> _metaLeaderboards = new();
        private readonly Dictionary<ulong, string> _playerNames = new();

        private readonly DoubleBufferQueue<ServiceMessage.LeaderboardScoreUpdateBatch> _scoreUpdateQueue = new();

        public bool IsInitialized { get; private set; }
        public SQLiteLeaderboardDBManager DBManager { get; private set; }
        public int LeaderboardCount { get => _leaderboards.Count; }
        public static LeaderboardDatabase Instance { get; } = new();

        private LeaderboardDatabase() { }

        /// <summary>
        /// Initializes the <see cref="LeaderboardDatabase"/> instance.
        /// </summary>
        public bool Initialize(SQLiteLeaderboardDBManager instance)
        {
            DBManager = instance;

            var stopwatch = Stopwatch.StartNew();

            var config = ConfigManager.Instance.GetConfig<LeaderboardsConfig>();

            // Create the leaderboards data directory if needed
            if (Directory.Exists(LeaderboardsDirectory) == false)
                Directory.CreateDirectory(LeaderboardsDirectory);

            // Initialize leaderboard database
            string databasePath = Path.Combine(LeaderboardsDirectory, config.DatabaseFile);
            bool noTables = false;
            DBManager.Initialize(databasePath, ref noTables);

            // Initialize leaderboards from prototypes if there is no data in the database
            string schedulePath = Path.Combine(LeaderboardsDirectory, config.ScheduleFile);
            if (noTables)
                GenerateTables(schedulePath);

            // Leaderboards that come with custom content are created and switched on automatically
            EnsureCustomLeaderboards(schedulePath, noTables);

            // Load and cache player names (remove/disable this if the number of accounts gets out of hand)
            if (IDBManager.Instance.GetPlayerNames(_playerNames))
                Logger.Info($"Loaded and cached {_playerNames.Count} player names");

            // Load the schedule and write changes to the database if needed
            List<DBLeaderboard> updatedLeaderboards = new();
            List<DBLeaderboardInstance> updatedInstances = new();
            if (LoadSchedule(schedulePath, updatedLeaderboards, updatedInstances))
                SaveScheduleChanges(updatedLeaderboards, updatedInstances);

            // Load leaderboards from the database
            LoadLeaderboards();

            // Send initial leaderboard state to game instances
            SendLeaderboardsToGames();

            IsInitialized = true;

            Logger.Info($"Initialized {_leaderboards.Count} leaderboards in {stopwatch.ElapsedMilliseconds} ms");
            return true;
        }

        /// <summary>
        /// Creates records for the leaderboards listed in Data/Game/CustomRegions/CustomLeaderboards.json and enables
        /// them in the schedule the first time they appear. Later changes to the schedule are left alone.
        /// </summary>
        private void EnsureCustomLeaderboards(string schedulePath, bool noTables)
        {
            string listPath = Path.Combine(FileHelper.DataDirectory, "Game", "CustomRegions", "CustomLeaderboards.json");
            if (File.Exists(listPath) == false)
                return;

            CustomLeaderboardList list = FileHelper.DeserializeJson<CustomLeaderboardList>(listPath);
            if (list?.leaderboards == null)
                return;

            HashSet<long> existing = DBManager.GetLeaderboards().Select(lb => lb.LeaderboardId).ToHashSet();
            List<LeaderboardScheduler> schedule = null;

            DateTime currentYear = new(DateTime.Now.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            long startTime = Clock.DateTimeToTimestamp(currentYear);

            foreach (string name in list.leaderboards)
            {
                PrototypeId dataRef = GameDatabase.GetPrototypeRefByName(name);
                if (Verify.IsTrue(dataRef != PrototypeId.Invalid, $"Unknown custom leaderboard {name}") == false)
                    continue;

                PrototypeGuid leaderboardId = GameDatabase.GetPrototypeGuid(dataRef);
                bool isNew = existing.Contains((long)leaderboardId) == false;

                // A freshly generated database already has the record, but disabled
                if (isNew == false && noTables == false)
                    continue;

                if (isNew)
                {
                    if (BuildDatabaseRecord(dataRef, startTime, out DBLeaderboard dbLeaderboard, out DBLeaderboardInstance dbInstance) == false)
                        continue;

                    DBManager.InsertLeaderboards(new List<DBLeaderboard> { dbLeaderboard });
                    DBManager.UpdateOrInsertInstances(new List<DBLeaderboardInstance> { dbInstance });
                }

                schedule ??= FileHelper.DeserializeJson<LeaderboardScheduler[]>(schedulePath, LeaderboardScheduler.JsonSerializerOptions).ToList();

                LeaderboardScheduler scheduler = schedule.FirstOrDefault(entry => entry.LeaderboardId == leaderboardId);
                if (scheduler == null)
                {
                    DBLeaderboard record = DBManager.GetLeaderboards().First(lb => lb.LeaderboardId == (long)leaderboardId);
                    schedule.Add(scheduler = new(record));
                }

                scheduler.IsEnabled = true;
                Logger.Info($"Enabled custom leaderboard {name}");
            }

            if (schedule != null)
                File.WriteAllText(schedulePath, JsonSerializer.Serialize(schedule, LeaderboardScheduler.JsonSerializerOptions));
        }

        /// <summary>
        /// Creates the database record for a leaderboard that is enabled in the schedule, but was not available when the database was generated.
        /// </summary>
        private DBLeaderboard AddMissingDatabaseRecord(PrototypeGuid leaderboardId)
        {
            PrototypeId dataRef = GameDatabase.GetDataRefByPrototypeGuid(leaderboardId);
            long startTime = Clock.DateTimeToTimestamp(new(DateTime.Now.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc));

            if (dataRef == PrototypeId.Invalid || BuildDatabaseRecord(dataRef, startTime, out DBLeaderboard dbLeaderboard, out DBLeaderboardInstance dbInstance) == false)
                return null;

            DBManager.InsertLeaderboards(new List<DBLeaderboard> { dbLeaderboard });
            DBManager.UpdateOrInsertInstances(new List<DBLeaderboardInstance> { dbInstance });
            Logger.Info($"Added missing leaderboard {dbLeaderboard.PrototypeName}");
            return dbLeaderboard;
        }

        private class CustomLeaderboardList
        {
            public string[] leaderboards { get; set; }
        }

        /// <summary>
        /// Loads leaderboard schedule from JSON and adds updated models to provided lists.
        /// Returns <see langword="true"/> if any changes were applied.
        /// </summary>
        private bool LoadSchedule(string schedulePath, List<DBLeaderboard> updatedLeaderboards, List<DBLeaderboardInstance> updatedInstances)
        {
            // Load schedule
            LeaderboardScheduler[] schedulers;

            try
            {
                schedulers = FileHelper.DeserializeJson<LeaderboardScheduler[]>(schedulePath, LeaderboardScheduler.JsonSerializerOptions);
                LeaderboardScheduler.ValidateMetaLeaderboards(schedulers);
            }
            catch (Exception e)
            {
                Verify.IsTrue(false, $"Schedule {schedulePath} deserialization failed - {e.Message}");
                return false;
            }

            // Load current leaderboard data from the database
            DBLeaderboard[] oldDbLeaderboards = DBManager.GetLeaderboards();

            // Apply schedule changes
            foreach (LeaderboardScheduler scheduler in schedulers)
            {
                DBLeaderboard oldDbLeaderboard = oldDbLeaderboards.FirstOrDefault(lb => lb.LeaderboardId == (long)scheduler.LeaderboardId);
                if (oldDbLeaderboard == null && scheduler.IsEnabled)
                    oldDbLeaderboard = AddMissingDatabaseRecord(scheduler.LeaderboardId);

                if (!Verify.IsNotNull(oldDbLeaderboard, $"Loaded scheduler {scheduler}, but found no record for it in the database"))
                    continue;

                // Skip unchanged
                if (scheduler.IsEquivalent(oldDbLeaderboard))
                    continue;

                // Add changed leaderboard
                DBLeaderboard updatedLeaderboard = scheduler.ApplyToDBLeaderboard(oldDbLeaderboard);
                updatedLeaderboards.Add(updatedLeaderboard);

                // Apply changes to instances if needed
                if (oldDbLeaderboard.IsEnabled == false)
                {
                    if (scheduler.IsEnabled)
                    {
                        // IsEnabled: False -> True
                        // Add new instance
                        DateTime activationDate = scheduler.CalcNextUtcActivationDate();

                        updatedInstances.Add(new DBLeaderboardInstance
                        {
                            InstanceId = oldDbLeaderboard.ActiveInstanceId + 1,
                            LeaderboardId = (long)scheduler.LeaderboardId,
                            State = LeaderboardState.eLBS_Created,
                            ActivationDate = Clock.DateTimeToTimestamp(activationDate),
                            Visible = true
                        });
                    }
                    else
                    {
                        // IsEnabled: False -> False
                        // Deactivate active instances
                        List<DBLeaderboardInstance> instances = DBManager.GetInstances((long)scheduler.LeaderboardId, 0);
                        foreach (DBLeaderboardInstance instance in instances)
                        {
                            updatedInstances.Add(new DBLeaderboardInstance
                            {
                                InstanceId = instance.InstanceId,
                                LeaderboardId = instance.LeaderboardId,
                                State = LeaderboardState.eLBS_Rewarded,
                                ActivationDate = instance.ActivationDate,
                                Visible = false
                            });
                        }
                    }
                }
                else
                {
                    // Update instances
                    List<DBLeaderboardInstance> instances = DBManager.GetInstances((long)scheduler.LeaderboardId, 0);
                    foreach (DBLeaderboardInstance instance in instances)
                    {
                        if (scheduler.IsEnabled)
                        {
                            // IsEnabled: True -> True
                            // Update instance
                            long activationDate = instance.ActivationDate;

                            if (scheduler.StartTime != oldDbLeaderboard.GetStartDateTime() || scheduler.MaxResetCount != oldDbLeaderboard.MaxResetCount)
                            {
                                // Find next activation time
                                DateTime nextEvent = scheduler.CalcNextUtcActivationDate();
                                activationDate = Clock.DateTimeToTimestamp(nextEvent);
                            }

                            updatedInstances.Add(new DBLeaderboardInstance
                            {
                                InstanceId = instance.InstanceId,
                                LeaderboardId = instance.LeaderboardId,
                                State = instance.State,
                                ActivationDate = activationDate,
                                Visible = true
                            });
                        }
                        else
                        {
                            // IsEnabled: True -> False
                            // Deactivate active instance
                            updatedInstances.Add(new DBLeaderboardInstance
                            {
                                InstanceId = instance.InstanceId,
                                LeaderboardId = instance.LeaderboardId,
                                State = LeaderboardState.eLBS_Rewarded,
                                ActivationDate = instance.ActivationDate,
                                Visible = false
                            });
                        }
                    }
                }
            }

            Logger.Info($"Loaded leaderboard schedule from {Path.GetFileName(schedulePath)}");

            return updatedLeaderboards.Count > 0;
        }

        /// <summary>
        /// Reloads the leaderboard schedule from JSON and reapplies it if needed.
        /// </summary>
        public void ReloadAndReapplySchedule()
        {
            lock (_leaderboardLock)
            {
                var config = ConfigManager.Instance.GetConfig<LeaderboardsConfig>();
                string schedulePath = Path.Combine(LeaderboardsDirectory, config.ScheduleFile);
                
                List<DBLeaderboard> updatedLeaderboards = new();
                List<DBLeaderboardInstance> updatedInstances = new();
                if (LoadSchedule(schedulePath, updatedLeaderboards, updatedInstances))
                {
                    SaveScheduleChanges(updatedLeaderboards, updatedInstances);
                    ApplyScheduleChanges(updatedLeaderboards, updatedInstances);
                }
            }
        }

        /// <summary>
        /// Saves leaderboard schedule changes to the database.
        /// </summary>
        private void SaveScheduleChanges(List<DBLeaderboard> updatedLeaderboards, List<DBLeaderboardInstance> updatedInstances)
        {
            // Write changes to the database
            DBManager.UpdateLeaderboards(updatedLeaderboards);
            DBManager.UpdateOrInsertInstances(updatedInstances);

            Logger.Info($"Saved schedule changes affecting {updatedLeaderboards.Count} leaderboard(s) and {updatedInstances.Count} instance(s) to the database");
        }

        /// <summary>
        /// Applies leaderboard schedule changes to runtime data.
        /// </summary>
        private void ApplyScheduleChanges(List<DBLeaderboard> updatedLeaderboards, List<DBLeaderboardInstance> updatedInstances)
        {            
            foreach (DBLeaderboard updatedLeaderboard in updatedLeaderboards)
            {
                Leaderboard leaderboard = GetLeaderboard((PrototypeGuid)updatedLeaderboard.LeaderboardId);
                if (leaderboard == null)
                    continue;                

                // Update leaderboard scheduler
                leaderboard.Scheduler.Initialize(updatedLeaderboard);

                // Update instances
                foreach (DBLeaderboardInstance updatedInstance in updatedInstances.Where(instance => instance.LeaderboardId == updatedLeaderboard.LeaderboardId))
                    leaderboard.RefreshInstance(updatedInstance);
            }

            Logger.Info($"Applied schedule changes affecting {updatedLeaderboards.Count} leaderboard(s) and {updatedInstances.Count} instance(s) to runtime data");
        }

        /// <summary>
        /// Loads <see cref="Leaderboard"/> data from the database.
        /// </summary>
        private void LoadLeaderboards()
        {
            foreach (var dbLeaderboard in DBManager.GetLeaderboards())
            {
                PrototypeGuid leaderboardId = (PrototypeGuid)dbLeaderboard.LeaderboardId;
                PrototypeId dataRef = GameDatabase.GetDataRefByPrototypeGuid(leaderboardId);
                if (!Verify.IsTrue(dataRef != PrototypeId.Invalid, $"No leaderboard data ref for guid {(ulong)leaderboardId}"))
                    continue;

                LeaderboardPrototype proto = dataRef.As<LeaderboardPrototype>();
                if (!Verify.IsNotNull(proto))
                    continue;

                Leaderboard leaderboard = new(proto, dbLeaderboard);
                if (proto.IsMetaLeaderboard)
                    _metaLeaderboards.Add(leaderboardId, leaderboard);
                else
                    _leaderboards.Add(leaderboardId, leaderboard);
            }
        }

        /// <summary>
        /// Sends the state of all leaderboards to the game instance service.
        /// </summary>
        private void SendLeaderboardsToGames()
        {
            List<ServiceMessage.LeaderboardStateChange> instances = new();

            foreach (var leaderboard in _leaderboards.Values)
                leaderboard.GetInstanceInfos(instances);

            foreach (var leaderboard in _metaLeaderboards.Values)
                leaderboard.GetInstanceInfos(instances);

            ServiceMessage.LeaderboardStateChangeList message = new(instances);
            ServerManager.Instance.SendMessageToService(GameServiceType.GameInstance, message);
        }

        /// <summary>
        /// Initializes database data.
        /// </summary>
        private void GenerateTables(string schedulePath)
        {
            List<DBLeaderboard> dbLeaderboards = new();
            List<DBLeaderboardInstance> dbInstances = new();
            List<LeaderboardScheduler> schedule = new();

            DateTime currentYear = new(DateTime.Now.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            long startTime = Clock.DateTimeToTimestamp(currentYear);

            foreach (PrototypeId dataRef in GameDatabase.DataDirectory.IteratePrototypesInHierarchy<LeaderboardPrototype>(PrototypeIterateFlags.NoAbstractApprovedOnly))
            {
                if (BuildDatabaseRecord(dataRef, startTime, out DBLeaderboard dbLeaderboard, out DBLeaderboardInstance dbInstance) == false)
                    continue;

                dbLeaderboards.Add(dbLeaderboard);
                schedule.Add(new(dbLeaderboard));
                dbInstances.Add(dbInstance);
            }

            string scheduleJson = JsonSerializer.Serialize(schedule, LeaderboardScheduler.JsonSerializerOptions);
            File.WriteAllText(schedulePath, scheduleJson);

            DBManager.InsertLeaderboards(dbLeaderboards);
            DBManager.UpdateOrInsertInstances(dbInstances);
        }

        private bool BuildDatabaseRecord(PrototypeId dataRef, long startTime, out DBLeaderboard dbLeaderboard, out DBLeaderboardInstance dbInstance)
        {
            dbLeaderboard = null;
            dbInstance = null;

            LeaderboardPrototype proto = GameDatabase.GetPrototype<LeaderboardPrototype>(dataRef);
            if (proto == null || proto.DesignState != DesignWorkflowState.Live || proto.Public == false)
                return false;

            PrototypeGuid leaderboardId = GameDatabase.GetPrototypeGuid(dataRef);
            ulong instanceId = Leaderboard.GenerateInitialInstanceId(leaderboardId);

            bool isEnabled = proto.ResetFrequency == LeaderboardResetFrequency.NeverReset;
            if (leaderboardId == (PrototypeGuid)16486420054343424221)   // Anniversary2016
                isEnabled = false;

            dbLeaderboard = new()
            {
                LeaderboardId = (long)leaderboardId,
                PrototypeName = dataRef.GetNameFormatted(),
                ActiveInstanceId = (long)instanceId,
                IsEnabled = isEnabled,
                StartTime = startTime,
                MaxResetCount = 0
            };

            dbInstance = new DBLeaderboardInstance
            {
                InstanceId = (long)instanceId,
                LeaderboardId = (long)leaderboardId,
                State = isEnabled ? LeaderboardState.eLBS_Created : LeaderboardState.eLBS_Rewarded,
                ActivationDate = 0,
                Visible = isEnabled
            };

            if (proto.IsMetaLeaderboard)
            {
                List<DBMetaEntry> dbMetaEntries = new();
                foreach (MetaLeaderboardEntryPrototype meta in proto.MetaLeaderboardEntries)
                {
                    PrototypeGuid subLeaderboardId = GameDatabase.GetPrototypeGuid(meta.Leaderboard);
                    ulong subInstanceId = Leaderboard.GenerateInitialInstanceId(subLeaderboardId);
                    dbMetaEntries.Add(new DBMetaEntry
                    {
                        LeaderboardId = (long)leaderboardId,
                        InstanceId = (long)instanceId,
                        SubLeaderboardId = (long)subLeaderboardId,
                        SubInstanceId = (long)subInstanceId
                    });
                }
                DBManager.InsertMetaEntries(dbMetaEntries);
            }

            return true;
        }

        public bool CreateMissingDatabaseRecord(PrototypeId dataRef)
        {
            lock (_leaderboardLock)
            {
                PrototypeGuid leaderboardId = GameDatabase.GetPrototypeGuid(dataRef);
                DBLeaderboard[] existing = DBManager.GetLeaderboards();
                if (existing.Any(lb => lb.LeaderboardId == (long)leaderboardId))
                    return false;

                DateTime currentYear = new(DateTime.Now.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                long startTime = Clock.DateTimeToTimestamp(currentYear);

                if (BuildDatabaseRecord(dataRef, startTime, out DBLeaderboard dbLeaderboard, out DBLeaderboardInstance dbInstance) == false)
                    return false;

                DBManager.InsertLeaderboards(new List<DBLeaderboard> { dbLeaderboard });
                DBManager.UpdateOrInsertInstances(new List<DBLeaderboardInstance> { dbInstance });

                LeaderboardPrototype proto = dataRef.As<LeaderboardPrototype>();
                if (proto == null)
                    return true;

                Leaderboard leaderboard = new(proto, dbLeaderboard);
                if (proto.IsMetaLeaderboard)
                    _metaLeaderboards.TryAdd(leaderboardId, leaderboard);
                else
                    _leaderboards.TryAdd(leaderboardId, leaderboard);

                SendLeaderboardsToGames();
                return true;
            }
        }

        /// <summary>
        /// Returns a <see cref="string"/> containing the name of the specified player participant. 
        /// </summary>
        public string GetPlayerNameById(ulong participantId)
        {
            lock (_leaderboardLock)
            {
                // Check name cache
                if (_playerNames.TryGetValue(participantId, out string playerName))
                    return playerName;

                // Query the database if not cached
                if (IDBManager.Instance.TryGetPlayerName(participantId, out playerName) == false)
                {
                    playerName = $"Player{participantId}";
                    Logger.Warn($"GetPlayerNameById(): Failed to get player name for participant 0x{participantId:X}");
                }

                _playerNames[participantId] = playerName;
                return playerName;
            }
        }

        /// <summary>
        /// Builds a <see cref="LeaderboardReport"/> for the provided <see cref="NetMessageLeaderboardRequest"/>.
        /// </summary>
        public LeaderboardReport GetLeaderboardReport(NetMessageLeaderboardRequest request)
        {
            PrototypeGuid leaderboardId = 0;
            ulong instanceId = 0;

            LeaderboardReport.Builder report = LeaderboardReport.CreateBuilder()
                .SetNextUpdateTimeIntervalMS(UpdateTimeIntervalMS);

            lock (_leaderboardLock)
            {
                if (request.HasPlayerScoreQuery)
                {
                    LeaderboardPlayerScoreQuery query = request.PlayerScoreQuery;
                    leaderboardId = (PrototypeGuid)query.LeaderboardId;
                    instanceId = query.InstanceId;
                    ulong playerId = query.PlayerId;
                    ulong avatarId = query.HasAvatarId ? query.AvatarId : 0;

                    if (GetLeaderboardScoreData(leaderboardId, instanceId, playerId, avatarId, out LeaderboardScoreData scoreData))
                        report.SetScoreData(scoreData);
                }

                if (request.HasGuildScoreQuery) // Not used
                {
                    LeaderboardGuildScoreQuery query = request.GuildScoreQuery;
                    leaderboardId = (PrototypeGuid)query.LeaderboardId;
                    instanceId = query.InstanceId;
                    ulong guildId = query.GuildId;

                    if (GetLeaderboardScoreData(leaderboardId, instanceId, guildId, 0, out LeaderboardScoreData scoreData))
                        report.SetScoreData(scoreData);
                }

                if (request.HasMetaScoreQuery) // Tournament: Civil War
                {
                    LeaderboardMetaScoreQuery query = request.MetaScoreQuery;
                    leaderboardId = (PrototypeGuid)query.LeaderboardId;
                    instanceId = query.InstanceId;
                    ulong playerId = query.PlayerId;

                    if (GetLeaderboardScoreData(leaderboardId, instanceId, playerId, 0, out LeaderboardScoreData scoreData))
                        report.SetScoreData(scoreData);
                }

                if (request.HasDataQuery)
                {
                    LeaderboardDataQuery query = request.DataQuery;
                    leaderboardId = (PrototypeGuid)query.LeaderboardId;
                    instanceId = query.InstanceId;

                    if (GetLeaderboardTableData(leaderboardId, instanceId, out LeaderboardTableData tableData))
                        report.SetTableData(tableData);
                }
            }

            report.SetLeaderboardId((ulong)leaderboardId).SetInstanceId(instanceId);

            return report.Build();
        }

        /// <summary>
        /// Retrieves the <see cref="LeaderboardTableData"/> for the specified leaderboard instance.
        /// </summary>
        private bool GetLeaderboardTableData(PrototypeGuid leaderboardId, ulong instanceId, out LeaderboardTableData tableData)
        {
            tableData = null;
            
            Leaderboard leaderboard = GetLeaderboard(leaderboardId);
            if (leaderboard == null)
                return false;

            LeaderboardInstance instance = leaderboard.GetInstance(instanceId);
            if (instance == null)
                return false;

            tableData = instance.GetTableData();
            return true;
        }

        /// <summary>
        /// Builds <see cref="LeaderboardScoreData"/> for a participant in the specified leaderboard instance.
        /// </summary>
        private bool GetLeaderboardScoreData(PrototypeGuid leaderboardId, ulong instanceId, ulong participantId, ulong avatarId, 
            out LeaderboardScoreData scoreData)
        {
            scoreData = null;

            Leaderboard leaderboard = GetLeaderboard(leaderboardId);
            if (leaderboard == null)
                return false;

            LeaderboardType type = leaderboard.Prototype.Type;

            LeaderboardInstance instance = leaderboard.GetInstance(instanceId);
            if (instance == null)
                return false;

            LeaderboardEntry entry;
            if (type == LeaderboardType.MetaLeaderboard)
            {
                PrototypeGuid subLeaderboardId = instance.GetSubLeaderboardId(participantId);
                entry = instance.GetEntry((ulong)subLeaderboardId, avatarId);
            }
            else
            {
                entry = instance.GetEntry(participantId, avatarId);
            }

            if (entry == null)
                return false;

            LeaderboardScoreData.Builder scoreDataBuilder = LeaderboardScoreData.CreateBuilder()
                .SetLeaderboardId((ulong)leaderboardId);

            if (instanceId != 0)
                scoreDataBuilder.SetInstanceId(instanceId);

            if (type == LeaderboardType.Player) 
            {
                scoreDataBuilder.SetAvatarId(avatarId);
                scoreDataBuilder.SetPlayerId(participantId);
            }

            if (type == LeaderboardType.Guild)
                scoreDataBuilder.SetGuildId(participantId);

            scoreDataBuilder.SetScore(entry.Score);
            scoreDataBuilder.SetPercentileBucket((uint)instance.GetPercentileBucket(entry));

            scoreData = scoreDataBuilder.Build();

            return true;
        }

        /// <summary>
        /// Returns the <see cref="Leaderboard"/> with the specified <see cref="PrototypeGuid"/>.
        /// </summary>
        public Leaderboard GetLeaderboard(PrototypeGuid leaderboardId)
        {
            lock (_leaderboardLock)
            {
                if (_leaderboards.TryGetValue(leaderboardId, out Leaderboard leaderboard))
                    return leaderboard;

                if (_metaLeaderboards.TryGetValue(leaderboardId, out Leaderboard metaLeaderboard))
                    return metaLeaderboard;

                return null;
            }
        }

        /// <summary>
        /// Enqueues a <see cref="ServiceMessage.LeaderboardScoreUpdateBatch"/> to be processed during the next update.
        /// </summary>
        public void EnqueueLeaderboardScoreUpdate(in ServiceMessage.LeaderboardScoreUpdateBatch leaderboardScoreUpdateBatch)
        {
            _scoreUpdateQueue.Enqueue(leaderboardScoreUpdateBatch);
        }

        /// <summary>
        /// Processes queued <see cref="ServiceMessage.LeaderboardScoreUpdateBatch"/> instances.
        /// </summary>
        public void ProcessLeaderboardScoreUpdateQueue()
        {
            _scoreUpdateQueue.Swap();

            while (_scoreUpdateQueue.CurrentCount > 0)
            {
                ServiceMessage.LeaderboardScoreUpdateBatch batch = _scoreUpdateQueue.Dequeue();
                for (int i = 0; i < batch.Count; i++)
                {
                    ref ServiceMessage.LeaderboardScoreUpdate update = ref batch[i];
                    Leaderboard leaderboard = GetLeaderboard((PrototypeGuid)update.LeaderboardId);
                    leaderboard?.OnScoreUpdate(ref update);
                }

                batch.Destroy();
            }
        }

        /// <summary>
        /// Adds all <see cref="Leaderboard">Leaderboards</see> to the provided <see cref="List{T}"/>.
        /// </summary>
        public void GetLeaderboards(List<Leaderboard> leaderboards)
        {
            lock (_leaderboardLock)
            {
                leaderboards.AddRange(_leaderboards.Values);
                leaderboards.AddRange(_metaLeaderboards.Values);
            }
        }

        /// <summary>
        /// Updates the state of all <see cref="Leaderboard">Leaderboards</see>.
        /// </summary>
        public void UpdateState()
        {
            using var leaderboardsHandle = ListPool<Leaderboard>.Get(out List<Leaderboard> leaderboards);
            GetLeaderboards(leaderboards);

            DateTime updateTime = Clock.UtcNowPrecise;
            foreach (Leaderboard leaderboard in leaderboards)
                leaderboard.UpdateState(updateTime);
        }

        /// <summary>
        /// Saves all <see cref="LeaderboardEntry"/> instances for all active leaderboards to the database.
        /// </summary>
        public void Save()
        {
            using var leaderboardsHandle = ListPool<Leaderboard>.Get(out List<Leaderboard> leaderboards);
            GetLeaderboards(leaderboards);

            foreach (var leaderboard in leaderboards)                
                leaderboard.ActiveInstance?.SaveEntries(true);
        }

        /// <summary>
        /// Searches for the <see cref="LeaderboardInstance"/> with the specified instance id.
        /// </summary>
        public LeaderboardInstance FindInstance(ulong instanceId)
        {
            using var leaderboardsHandle = ListPool<Leaderboard>.Get(out List<Leaderboard> leaderboards);
            GetLeaderboards(leaderboards);

            foreach (Leaderboard leaderboard in leaderboards)
                foreach (LeaderboardInstance instance in leaderboard.Instances)
                    if (instance.InstanceId == instanceId)
                        return instance;

            return null;
        }
    }
}

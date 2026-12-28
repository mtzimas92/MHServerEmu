using Gazillion;
using MHServerEmu.Core.Extensions;
using MHServerEmu.Core.Logging;
using MHServerEmu.Core.Memory;
using MHServerEmu.Core.VectorMath;
using MHServerEmu.Games.Entities;
using MHServerEmu.Games.Entities.Avatars;
using MHServerEmu.Games.Events;
using MHServerEmu.Games.Events.Templates;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.GameData.Prototypes;
using MHServerEmu.Games.Loot;
using MHServerEmu.Games.MetaGames;
using MHServerEmu.Games.MetaGames.GameModes;
using MHServerEmu.Games.MythicRifts;
using MHServerEmu.Games.Properties;
using MHServerEmu.Games.Regions;
using MHServerEmu.Games.UI.Widgets;

namespace MHServerEmu.Games.AgeOfDoom;

/// <summary>
/// Runs Age of Doom. The region, the stages with their enemies, the progress bars and the rewards are data in patch.sip
/// (sipbuild/ageofdoom/gen.py explains the format); this class handles the order, cutscenes, timer, respawns and first completion.
/// </summary>
public sealed class AgeOfDoomGameMode : MetaGameMode
{
    private const string FirstCompletionClaimId = "age-of-doom:first-completion";
    private const long LifetimeClaimPeriod = 0;
    private enum Phase { Cinematic, Battle, Complete, Failed }

    private static readonly Logger Logger = LogManager.CreateLogger();
    private static readonly AgeOfDoomTuning Tuning = AgeOfDoomTuning.Load();
    private static readonly Dictionary<(ulong, ulong), RunState> Runs = new();

    private readonly Event<EntityDeadGameEvent>.Action _entityDeadAction;
    private readonly Event<EntityEnteredWorldGameEvent>.Action _entityEnteredWorldAction;
    private readonly Event<CinematicFinishedGameEvent>.Action _cinematicFinishedAction;
    private readonly EventPointer<TickEvent> _tickEvent = new();
    private readonly EventPointer<TimeoutEvent> _timeoutEvent = new();
    private readonly EventPointer<CinematicTimeoutEvent> _cinematicTimeoutEvent = new();
    private readonly HashSet<PrototypeId> _spawnFailureWarned = new();
    private readonly PrototypeId[] _stages;
    private RunState _run;
    public static bool IsEnabled => Tuning.Enabled && RegionRef != PrototypeId.Invalid;
    private static PrototypeId RegionRef => GameDatabase.GetPrototypeRefByName(Tuning.RegionPrototype);

    public AgeOfDoomGameMode(MetaGame metaGame, MetaGameModePrototype proto) : base(metaGame, proto)
    {
        _entityDeadAction = OnEntityDead;
        _entityEnteredWorldAction = OnEntityEnteredWorld;
        _cinematicFinishedAction = OnCinematicFinished;
        _stages = (proto as MetaGameStateModePrototype)?.States ?? Array.Empty<PrototypeId>();
    }

    public static bool ShouldReplace(MetaGame metaGame)
    {
        return Tuning.Enabled && metaGame != null &&
            metaGame.PrototypeDataRef == GameDatabase.GetPrototypeRefByName(Tuning.MetaGamePrototype);
    }

    public static bool TryHandleDeathRelease(Avatar avatar, DeathReleaseRequestType requestType)
    {
        if (avatar == null || requestType != DeathReleaseRequestType.Checkpoint)
            return false;

        Region region = avatar.Region;
        Player player = avatar.GetOwnerOfType<Player>();
        if (player == null || IsPlayableRegion(region) == false)
            return false;

        // A region transfer is already in flight (e.g. duplicate release request); don't start a
        // second one and don't fall through to the native path, which would also teleport.
        if (player.PlayerConnection == null || player.PlayerConnection.HasPendingRegionTransfer)
            return true;

        PrototypeId targetRef = GameDatabase.GetPrototypeRefByName(Tuning.RespawnTargetPrototype);
        RegionConnectionTargetPrototype targetProto = targetRef.As<RegionConnectionTargetPrototype>();
        if (targetProto == null)
        {
            Logger.Warn($"[AgeOfDoom] respawn target '{Tuning.RespawnTargetPrototype}' is invalid; falling back to native death release for {player}.");
            return false;
        }

        Vector3 position = Vector3.Zero;
        Orientation orientation = Orientation.Zero;
        PrototypeId cellRef = GameDatabase.GetDataRefByAsset(targetProto.Cell);
        if (region.FindTargetLocation(ref position, ref orientation, targetProto.Area, cellRef, targetProto.Entity) == false)
        {
            Logger.Warn($"[AgeOfDoom] respawn target location not found in region 0x{region.Id:X}; falling back to native death release for {player}.");
            return false;
        }

        position = RegionLocation.ProjectToFloor(region, position);

        using var teleporterHandle = TeleporterPool.Get(out Teleporter teleporter);
        teleporter.Initialize(player, TeleportContextEnum.TeleportContext_Resurrect);
        teleporter.DifficultyTierRef = region.DifficultyTierRef;
        return teleporter.TeleportToRegionLocation(region.Id, position);
    }

    private static bool IsPlayableRegion(Region region) => IsEnabled && region?.PrototypeDataRef == RegionRef;

    public override void OnActivate()
    {
        MetaGame.Properties[PropertyEnum.MetaGameIgnoreDeathLimits] = true;
        Region.EntityEnteredWorldEvent.RemoveAction(_entityEnteredWorldAction);
        Region.EntityEnteredWorldEvent.AddActionBack(_entityEnteredWorldAction);

        // Do not call the native mode activation: the states are stages, played by this class one at a time.
        _startTime = Game.CurrentTime;
        var key = (Game.Id, MetaGame.Id);
        if (Runs.TryGetValue(key, out _run) && _run.Started)
        {
            // The mode was recreated for a run that is already going: reschedule its timeout.
            if (_run.TimerRunning)
            {
                _run.TimeRemaining -= Game.CurrentTime - _run.TimerResumedAt;
                _run.TimerRunning = false;
                ResumeRunTimer();
            }

            Region.EntityDeadEvent.RemoveAction(_entityDeadAction);
            Region.EntityDeadEvent.AddActionBack(_entityDeadAction);
            Region.CinematicFinishedEvent.RemoveAction(_cinematicFinishedAction);
            Region.CinematicFinishedEvent.AddActionBack(_cinematicFinishedAction);
            foreach (Player player in MetaGame.Players)
                RegisterParticipant(player);
            RefreshUI();
            if (_run.Phase == Phase.Cinematic)
            {
                if (_run.CinematicStarted)
                    ScheduleCinematicTimeout();
                else
                    StartPendingCinematic();
            }
            ScheduleTick();
            return;
        }

        _run = new() { Started = true, Phase = Phase.Cinematic, StartedAt = Game.CurrentTime };
        Runs[key] = _run;
        Region.EntityDeadEvent.AddActionBack(_entityDeadAction);
        Region.CinematicFinishedEvent.AddActionBack(_cinematicFinishedAction);
        foreach (Player player in MetaGame.Players)
            RegisterParticipant(player);
        SetModeText(Prototype.Name);
        LogRun("start", $"timeLimitMinutes={Tuning.TimeLimitMinutes}");
        BeginStage(0);
        ScheduleTick();
    }

    public override void OnAddPlayer(Player player)
    {
        if (_run?.Phase == Phase.Cinematic && _run.CinematicStarted == false)
            StartPendingCinematic();
        RefreshUI();
    }

    private void OnEntityEnteredWorld(in EntityEnteredWorldGameEvent evt)
    {
        if (_run == null || evt.Entity is not Avatar avatar)
            return;

        Player player = avatar.GetOwnerOfType<Player>();
        if (player == null)
            return;

        // Anyone who enters while the run is live is part of it, including a player coming back
        // from a respawn transfer. Entering after completion never makes a player a participant.
        if (_run.IsFinished == false)
        {
            RegisterParticipant(player);
            return;
        }

        // Late claim: a participant who was respawning (out of world) when the run completed is
        // paid as soon as their avatar re-enters the region. GrantCompletionRewards enforces
        // participation and RewardedPlayers prevents double payment.
        if (_run.Phase == Phase.Complete)
            GrantCompletionRewards(player);
    }

    public override void OnDeactivate()
    {
        Region?.EntityDeadEvent.RemoveAction(_entityDeadAction);
        Region?.EntityEnteredWorldEvent.RemoveAction(_entityEnteredWorldAction);
        Region?.CinematicFinishedEvent.RemoveAction(_cinematicFinishedAction);
        Game?.GameEventScheduler?.CancelAllEvents(_pendingEvents);
    }

    public override void OnDestroy()
    {
        Region?.EntityDeadEvent.RemoveAction(_entityDeadAction);
        Region?.EntityEnteredWorldEvent.RemoveAction(_entityEnteredWorldAction);
        Region?.CinematicFinishedEvent.RemoveAction(_cinematicFinishedAction);
        Runs.Remove((Game.Id, MetaGame.Id));
        base.OnDestroy();
    }

    private void OnEntityDead(in EntityDeadGameEvent evt)
    {
        if (_run?.Phase != Phase.Battle || evt.Defender == null || _run.Entities.Remove(evt.Defender.Id) == false)
            return;

        _run.Progress++;
        RefreshUI();
        if (_run.Pending.Count > 0 || _run.Entities.Count > 0)
            return;

        if (++_run.StepIndex < CurrentStage.PopulationObjects.Length)
            BeginStep();
        else
            BeginStage(_run.StageIndex + 1);
    }

    private MetaStatePopulationMaintainPrototype CurrentStage =>
        _run != null && _run.StageIndex < _stages.Length ? _stages[_run.StageIndex].As<MetaStatePopulationMaintainPrototype>() : null;

    /// <summary>
    /// Plays the cutscene configured before the stage, if any, and then starts it. The index after the last stage completes the run.
    /// </summary>
    private void BeginStage(int stageIndex)
    {
        ClearWidget();
        _run.StageIndex = stageIndex;
        _run.StepIndex = 0;
        _run.Progress = 0;
        _run.Required = 0;
        _run.Pending.Clear();
        _run.Entities.Clear();

        string cinematicName = Tuning.Cinematics.Find(cinematic => cinematic.BeforeStage == stageIndex)?.Movie;
        if (string.IsNullOrWhiteSpace(cinematicName))
        {
            StartStage();
            return;
        }

        PrototypeId cinematicRef = GameDatabase.GetPrototypeRefByName(cinematicName);
        if (cinematicRef.As<FullscreenMoviePrototype>() == null)
        {
            Logger.Warn($"[AgeOfDoom] invalid cinematic prototype '{cinematicName}'.");
            StartStage();
            return;
        }

        _run.Phase = Phase.Cinematic;
        _run.PendingCinematicPlayers.Clear();
        _run.PendingCinematicRef = cinematicRef;
        _run.CinematicStarted = false;
        LogRun("stage", $"cutscene before={stageIndex + 1}/{_stages.Length}");
        StartPendingCinematic();
    }

    private void StartStage()
    {
        if (_run.StageIndex >= _stages.Length)
        {
            CompleteRun();
            return;
        }

        StartRunTimer();
        _run.Phase = Phase.Battle;
        MetaStatePopulationMaintainPrototype stage = CurrentStage;
        int players = stage?.Respawn == true ? CountPlayers() : 1;
        _run.Steps.Clear();
        if (stage?.PopulationObjects != null)
        {
            foreach (PopulationRequiredObjectPrototype step in stage.PopulationObjects)
            {
                List<PrototypeId> enemies = new();
                for (int i = 0; i < step.Count * players; i++)
                    AddEnemies(step.GetPopObject(), enemies);
                _run.Steps.Add(enemies);
            }
        }

        _run.Required = _run.Steps.Sum(enemies => enemies.Count);
        LogRun("stage", $"stage={_run.StageIndex + 1}/{_stages.Length} {_stages[_run.StageIndex].GetNameFormatted()} enemies={_run.Required}");
        if (_run.Steps.Count == 0 || _run.Steps.Exists(enemies => enemies.Count == 0))
        {
            Logger.Warn($"[AgeOfDoom] stage {_stages[_run.StageIndex].GetName()} has a step without enemies; the run cannot continue.");
            FailRun();
            return;
        }

        BeginStep();
    }

    private void BeginStep()
    {
        _run.Pending.Clear();
        _run.Pending.AddRange(_run.Steps[_run.StepIndex]);
        SpawnPending();
        RefreshUI();
    }

    /// <summary>
    /// Adds the enemies of a population object: a single entity, every entity of a fixed cluster, or random picks from a mixed one.
    /// </summary>
    private void AddEnemies(PopulationObjectPrototype populationObject, List<PrototypeId> enemies)
    {
        switch (populationObject)
        {
            case PopulationEntityPrototype single:
                enemies.Add(single.Entity);
                break;

            case PopulationClusterFixedPrototype cluster:
                if (cluster.Entities.HasValue())
                    enemies.AddRange(cluster.Entities);
                if (cluster.EntityEntries.HasValue())
                    foreach (EntityCountEntryPrototype entry in cluster.EntityEntries)
                        for (int i = 0; i < entry.Count; i++)
                            enemies.Add(entry.Entity);
                break;

            case PopulationClusterMixedPrototype mixed when mixed.Choices.HasValue():
                int picks = Game.Random.Next(mixed.Min, mixed.Max + 1);
                for (int i = 0; i < picks; i++)
                    AddEnemies(mixed.Choices[Game.Random.Next(0, mixed.Choices.Length)], enemies);
                break;

            default:
                Logger.Warn($"[AgeOfDoom] unsupported population object {populationObject}.");
                break;
        }
    }

    private void SpawnPending()
    {
        int count = _run.Pending.Count;
        bool waves = CurrentStage.Respawn;
        if (waves)
        {
            int players = CountPlayers();
            if (_run.Entities.Count >= Math.Max(3, Tuning.MaximumLivingEnemiesPerPlayer * players))
                return;
            count = Math.Min(count, players * 4);
        }

        // An enemy that finds no room stays in the list for the next tick.
        for (int i = count - 1; i >= 0; i--)
        {
            if (SpawnAgent(_run.Pending[i], waves == false))
                _run.Pending.RemoveAt(i);
        }
    }

    private void StartPendingCinematic()
    {
        if (_run?.Phase != Phase.Cinematic || _run.CinematicStarted ||
            _run.PendingCinematicRef == PrototypeId.Invalid)
            return;

        foreach (Player player in MetaGame.Players)
        {
            if (player?.CurrentAvatar?.IsInWorld != true || player.CurrentAvatar.Region != Region)
                continue;

            _run.PendingCinematicPlayers.Add(player.Id);
            player.QueueFullscreenMovie(_run.PendingCinematicRef);
        }

        if (_run.PendingCinematicPlayers.Count == 0)
            return;

        _run.CinematicStarted = true;
        ScheduleCinematicTimeout();
    }

    private void OnCinematicFinished(in CinematicFinishedGameEvent evt)
    {
        if (_run?.Phase != Phase.Cinematic || evt.MovieRef != _run.PendingCinematicRef || evt.Player == null)
            return;

        if (_run.PendingCinematicPlayers.Remove(evt.Player.Id) && _run.PendingCinematicPlayers.Count == 0)
            CompleteCinematicTransition();
    }

    private void CompleteCinematicTransition()
    {
        if (_run == null || _run.Phase != Phase.Cinematic)
            return;

        if (_cinematicTimeoutEvent.IsValid)
            Game?.GameEventScheduler?.CancelEvent(_cinematicTimeoutEvent);

        _run.PendingCinematicRef = PrototypeId.Invalid;
        _run.CinematicStarted = false;
        _run.PendingCinematicPlayers.Clear();

        StartStage();
    }

    private void StartRunTimer()
    {
        if (_run.TimerStarted || Tuning.TimeLimitMinutes <= 0)
            return;

        _run.TimerStarted = true;
        _run.TimeRemaining = TimeSpan.FromMinutes(Tuning.TimeLimitMinutes);
        ResumeRunTimer();
    }

    private void ResumeRunTimer()
    {
        if (_run == null || _run.TimerStarted == false || _run.TimerRunning || _run.IsFinished)
            return;

        if (_run.TimeRemaining < TimeSpan.FromSeconds(1))
            _run.TimeRemaining = TimeSpan.FromSeconds(1);

        _run.TimerRunning = true;
        _run.TimerResumedAt = Game.CurrentTime;
        SendStartPvPTimer(_run.TimeRemaining, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);
        Schedule(_timeoutEvent, _run.TimeRemaining);
    }

    private void PauseRunTimer()
    {
        if (_run == null || _run.TimerRunning == false)
            return;

        _run.TimeRemaining -= Game.CurrentTime - _run.TimerResumedAt;
        _run.TimerRunning = false;
        if (_timeoutEvent.IsValid)
            Game?.GameEventScheduler?.CancelEvent(_timeoutEvent);
        SendStopPvPTimer();
    }

    private void OnRunTimeout()
    {
        _timeoutEvent.Set(null);
        if (_run == null || _run.IsFinished)
            return;

        // A run whose final cutscene has started is not failed; it completes when the cutscene ends.
        if (_run.Phase == Phase.Cinematic && _run.StageIndex >= _stages.Length)
        {
            _run.TimerRunning = false;
            _run.TimeRemaining = TimeSpan.Zero;
            LogRun("timeout-ignored", "reason=final-cutscene");
            return;
        }

        _run.TimerRunning = false;
        _run.TimeRemaining = TimeSpan.Zero;
        LogRun("timeout", $"stage={_run.StageIndex + 1}/{_stages.Length} progress={_run.Progress}/{_run.Required}");
        foreach (Player player in MetaGame.Players)
            Game.ChatManager?.SendChatFromCustomSystem(player,
                $"[Age of Doom] Time is up ({Tuning.TimeLimitMinutes} minutes). The run has failed and no rewards will be granted.", showSender: false);
        FailRun();
    }

    private void ScheduleCinematicTimeout() =>
        Schedule(_cinematicTimeoutEvent, TimeSpan.FromSeconds(Math.Max(1, Tuning.CinematicTimeoutSeconds)));

    private void ScheduledCinematicTimeout()
    {
        _cinematicTimeoutEvent.Set(null);
        CompleteCinematicTransition();
    }

    private void ScheduledTick()
    {
        _tickEvent.Set(null);
        if (_run == null || _run.IsFinished) return;

        if (_run.Phase == Phase.Cinematic)
        {
            if (_run.CinematicStarted == false)
                StartPendingCinematic();
            _run.PendingCinematicPlayers.RemoveWhere(id =>
            {
                Player player = Game.EntityManager.GetEntity<Player>(id);
                return player?.CurrentAvatar?.IsInWorld != true || player.CurrentAvatar.Region != Region;
            });
            if (_run.CinematicStarted && _run.PendingCinematicPlayers.Count == 0)
                CompleteCinematicTransition();
        }
        else
        {
            // Enemies that disappeared without dying go back to the list.
            foreach ((ulong id, PrototypeId enemy) in _run.Entities.ToArray())
            {
                if (Game.EntityManager.GetEntity<WorldEntity>(id) != null)
                    continue;
                _run.Entities.Remove(id);
                _run.Pending.Add(enemy);
            }

            SpawnPending();
            if (CurrentStage.Respawn == false)
                EnsureTargets();
        }
        if (_run.IsFinished == false)
            ScheduleTick();
    }

    private bool SpawnAgent(PrototypeId enemyRef, bool assignTarget)
    {
        AgentPrototype proto = enemyRef.As<AgentPrototype>();
        if (proto == null)
        {
            // Not an agent: warn once per prototype instead of every tick.
            if (_spawnFailureWarned.Add(enemyRef))
                Logger.Warn($"[AgeOfDoom] spawn-failed prototype={enemyRef.GetName()} reason=not-an-agent");
            return false;
        }

        // No avatar is in the world (everyone is loading, respawning or gone), so there is nothing to spawn around.
        Avatar anchor = GetRandomAvatar();
        if (anchor == null)
            return false;

        Bounds spawnBounds = new();
        spawnBounds.InitializeFromPrototype(proto.Bounds);
        spawnBounds.Center = anchor.RegionLocation.Position;
        PositionCheckFlags positionFlags = PositionCheckFlags.CanBeBlockedEntity | PositionCheckFlags.CanPathTo;
        if (Region.ChooseRandomPositionNearPoint(
                ref spawnBounds,
                anchor.Locomotor.PathFlags,
                positionFlags,
                BlockingCheckFlags.CheckSpawns,
                Tuning.SpawnRadius * 0.35f,
                Tuning.SpawnRadius,
                out Vector3 position,
                maxPositionTests: 64) == false)
        {
            return false;
        }

        Cell cell = Region.GetCellAtPosition(position);
        if (cell == null)
            return false;

        position = RegionLocation.ProjectToFloor(Region, cell, position);
        if (proto.Bounds != null)
            position.Z += proto.Bounds.GetBoundHalfHeight();

        using var settingsHandle = EntitySettingsPool.Get(out EntitySettings settings);
        settings.EntityRef = proto.DataRef;
        settings.RegionId = Region.Id;
        settings.Cell = cell;
        settings.Position = position;
        settings.Orientation = Orientation.FromDeltaVector2D(anchor.RegionLocation.Position - position);
        settings.IsPopulation = true;
        using var propsHandle = PropertyCollectionPool.Get(out PropertyCollection props);
        int level = cell.Area.GetCharacterLevel(proto);
        props[PropertyEnum.CharacterLevel] = level;
        props[PropertyEnum.CombatLevel] = level;
        props[PropertyEnum.DifficultyTier] = Region.DifficultyTierRef;
        props[PropertyEnum.Rank] = proto.Rank?.DataRef ?? PrototypeId.Invalid;
        props[PropertyEnum.MissionXEncounterHostilityOk] = true;
        settings.Properties = props;

        Agent agent = Game.EntityManager.CreateEntity(settings) as Agent;
        if (agent?.IsInWorld != true)
        {
            agent?.Destroy();
            return false;
        }
        _run.Entities.Add(agent.Id, enemyRef);
        MythicRiftStandaloneBossFixups.Apply(agent, allowMissingAffixSettingsFallback: true);
        if (assignTarget)
            AssignNearestAvatarTarget(agent);
        MetaGame.DiscoverEntity(agent);
        return true;
    }

    private void EnsureTargets()
    {
        foreach (ulong entityId in _run.Entities.Keys)
        {
            Agent enemy = Game.EntityManager.GetEntity<Agent>(entityId);
            if (enemy?.IsInWorld == true && enemy.IsDead == false && enemy.AIController?.TargetEntity == null)
                AssignNearestAvatarTarget(enemy);
        }
    }

    private void AssignNearestAvatarTarget(Agent agent)
    {
        Avatar nearest = null;
        float nearestDistanceSq = float.MaxValue;
        foreach (Player player in MetaGame.Players)
        {
            Avatar avatar = player?.CurrentAvatar;
            if (avatar?.IsInWorld != true || avatar.IsDead)
                continue;

            float distanceSq = Vector3.DistanceSquared(agent.RegionLocation.Position, avatar.RegionLocation.Position);
            if (distanceSq >= nearestDistanceSq)
                continue;

            nearest = avatar;
            nearestDistanceSq = distanceSq;
        }

        if (nearest == null)
            return;

        agent.SetDormant(false);
        agent.AIController?.SetTargetEntity(nearest);
    }

    private void CompleteRun()
    {
        if (_run == null || _run.IsFinished)
            return;

        _run.Phase = Phase.Complete;
        LogRun("complete", "");
        RefreshUI();
        foreach (Player player in MetaGame.Players)
        {
            RegisterParticipant(player);
            player.OnScoringEvent(new(ScoringEventType.MetaGameModeComplete, Prototype));
            GrantCompletionRewards(player);
        }

        // The region stays open for the players in it and closes when the last one leaves, so the next entry starts a new run.
        Region.RequestShutdown();
    }

    private void RegisterParticipant(Player player)
    {
        if (player != null)
            _run?.ParticipantIds.Add(player.DatabaseUniqueId);
    }

    private void GrantCompletionRewards(Player player)
    {
        Avatar avatar = player?.CurrentAvatar;
        if (avatar?.IsInWorld != true || avatar.Region != Region ||
            _run.ParticipantIds.Contains(player.DatabaseUniqueId) == false ||
            _run.RewardedPlayers.Add(player.DatabaseUniqueId) == false)
            return;

        bool isFirstCompletion = player.OmegaContentRewardProgress.GetClaimedAmount(FirstCompletionClaimId, LifetimeClaimPeriod) == 0;
        int groundRecipientId = 1;
        foreach (AgeOfDoomRewardTuning reward in Tuning.CompletionRewards)
        {
            string tableName = isFirstCompletion && string.IsNullOrWhiteSpace(reward.FirstCompletionLootTable) == false
                ? reward.FirstCompletionLootTable
                : reward.LootTable;
            PrototypeId lootTableRef = GameDatabase.GetPrototypeRefByName(tableName);
            if (lootTableRef.As<LootTablePrototype>() == null)
            {
                Logger.Warn($"[AgeOfDoom] invalid reward loot table '{tableName}'.");
                continue;
            }

            using var inputSettingsHandle = LootInputSettingsPool.Get(out LootInputSettings inputSettings);
            inputSettings.Initialize(reward.LootContext, player, avatar, avatar.CharacterLevel);
            Game.LootManager.SpawnLootFromTable(lootTableRef, inputSettings, groundRecipientId++);
        }

        LogRun("reward", $"player={player.GetName()} firstCompletion={isFirstCompletion}");

        if (isFirstCompletion)
            player.OmegaContentRewardProgress.AddClaimedAmount(FirstCompletionClaimId, LifetimeClaimPeriod, 1);
    }

    private void FailRun()
    {
        if (_run == null || _run.IsFinished) return;
        _run.Phase = Phase.Failed;
        PauseRunTimer();
        foreach (ulong id in _run.Entities.Keys.ToArray()) Game.EntityManager.GetEntity<WorldEntity>(id)?.Destroy();
        _run.Entities.Clear();
        _run.Pending.Clear();
        ClearWidget();
        Region.RequestShutdown();
    }

    private void LogRun(string runEvent, string details)
    {
        if (_run == null)
            return;

        List<string> names = new();
        foreach (Player player in MetaGame.Players)
            if (player != null) names.Add(player.GetName());

        TimeSpan elapsed = Game.CurrentTime - _run.StartedAt;
        TimeSpan timeLeft = _run.TimerRunning ? _run.TimeRemaining - (Game.CurrentTime - _run.TimerResumedAt) : _run.TimeRemaining;
        Logger.Info($"[AgeOfDoom] run=0x{Region?.Id:X} event={runEvent} players=[{string.Join(",", names)}] " +
            $"elapsed={(int)elapsed.TotalMinutes}m{elapsed.Seconds:D2}s timeLeft={(int)timeLeft.TotalMinutes}m{timeLeft.Seconds:D2}s {details}".TrimEnd());
    }

    private Avatar GetRandomAvatar()
    {
        using var handle = ListPool<Avatar>.Get(out List<Avatar> avatars);
        foreach (Player player in MetaGame.Players)
            if (player?.CurrentAvatar?.IsInWorld == true) avatars.Add(player.CurrentAvatar);
        return avatars.Count > 0 ? avatars[Game.Random.Next(0, avatars.Count)] : null;
    }

    private int CountPlayers()
    {
        int count = 0;
        foreach (Player player in MetaGame.Players)
            if (player?.CurrentAvatar?.IsInWorld == true) count++;
        return Math.Max(1, count);
    }

    private void RefreshUI()
    {
        PrototypeId widgetRef = _run?.Phase == Phase.Battle ? CurrentStage?.UIWidget ?? PrototypeId.Invalid : PrototypeId.Invalid;
        if (widgetRef != PrototypeId.Invalid)
            MetaGame.GetWidget<UIWidgetGenericFraction>(widgetRef)?.SetCount(_run.Progress, Math.Max(1, _run.Required));
    }

    private void ClearWidget()
    {
        if (_run?.Required > 0)
            MetaGame.DeleteWidget(CurrentStage?.UIWidget ?? PrototypeId.Invalid);
    }

    private void ScheduleTick() => Schedule(_tickEvent, TimeSpan.FromSeconds(Math.Max(1, Tuning.SpawnIntervalSeconds)));

    private void Schedule<T>(EventPointer<T> pointer, TimeSpan delay) where T : CallMethodEvent<AgeOfDoomGameMode>, new()
    {
        if (pointer.IsValid || Game?.GameEventScheduler == null) return;
        Game.GameEventScheduler.ScheduleEvent(pointer, delay, _pendingEvents);
        pointer.Get().Initialize(this);
    }

    private sealed class RunState
    {
        public bool Started;
        public bool TimerStarted;
        public bool TimerRunning;
        public TimeSpan TimeRemaining;
        public TimeSpan TimerResumedAt;
        public TimeSpan StartedAt;
        public Phase Phase;
        public int StageIndex;
        public int StepIndex;
        public int Progress;
        public int Required;
        public readonly List<List<PrototypeId>> Steps = new();
        public readonly List<PrototypeId> Pending = new();
        public readonly Dictionary<ulong, PrototypeId> Entities = new();
        public PrototypeId PendingCinematicRef;
        public bool CinematicStarted;
        public readonly HashSet<ulong> PendingCinematicPlayers = new();
        public readonly HashSet<ulong> ParticipantIds = new();
        public readonly HashSet<ulong> RewardedPlayers = new();
        public bool IsFinished => Phase is Phase.Complete or Phase.Failed;
    }

    public sealed class TickEvent : CallMethodEvent<AgeOfDoomGameMode>
    {
        protected override CallbackDelegate GetCallback() => mode => mode.ScheduledTick();
    }

    public sealed class TimeoutEvent : CallMethodEvent<AgeOfDoomGameMode>
    {
        protected override CallbackDelegate GetCallback() => mode => mode.OnRunTimeout();
    }

    public sealed class CinematicTimeoutEvent : CallMethodEvent<AgeOfDoomGameMode>
    {
        protected override CallbackDelegate GetCallback() => mode => mode.ScheduledCinematicTimeout();
    }
}

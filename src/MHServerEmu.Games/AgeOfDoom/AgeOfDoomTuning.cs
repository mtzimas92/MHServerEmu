using System.Text.Json;
using System.Text.Json.Serialization;
using MHServerEmu.Core.Helpers;
using MHServerEmu.Games.Loot;

namespace MHServerEmu.Games.AgeOfDoom;

public sealed class AgeOfDoomTuning
{
    public const string RelativeConfigPath = "Game/AgeOfDoom/AgeOfDoom.json";
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        Converters = { new JsonStringEnumConverter() }
    };

    public bool Enabled { get; set; } = true;
    public string RegionPrototype { get; set; } = "Regions/Custom/AgeOfDoom/AgeOfDoomRegion.prototype";
    public string MetaGamePrototype { get; set; } = "Metagame/Custom/AgeOfDoom/AgeOfDoom.prototype";
    public string RespawnTargetPrototype { get; set; } = "Regions/Custom/AgeOfDoom/AgeOfDoomTarget.prototype";
    public int TimeLimitMinutes { get; set; } = 50;
    public int SpawnIntervalSeconds { get; set; } = 4;
    public int MaximumLivingEnemiesPerPlayer { get; set; } = 12;
    public float SpawnRadius { get; set; } = 700f;
    public int CinematicTimeoutSeconds { get; set; } = 180;
    public List<AgeOfDoomCinematicTuning> Cinematics { get; set; } = new();
    public List<AgeOfDoomRewardTuning> CompletionRewards { get; set; } = new();

    public static string ConfigPath => Path.Combine(FileHelper.DataDirectory, RelativeConfigPath);

    public static AgeOfDoomTuning Load()
    {
        if (File.Exists(ConfigPath) == false)
            return new() { Enabled = false };

        AgeOfDoomTuning tuning = FileHelper.DeserializeJson<AgeOfDoomTuning>(ConfigPath, JsonOptions) ?? new() { Enabled = false };
        tuning.Cinematics ??= new();
        tuning.CompletionRewards ??= new();
        return tuning;
    }
}

/// <summary>
/// A cutscene played before a stage. Stages count from 0; the number after the last stage plays before the rewards.
/// </summary>
public sealed class AgeOfDoomCinematicTuning
{
    public int BeforeStage { get; set; }
    public string Movie { get; set; }
}

/// <summary>
/// A loot table rolled for every participant when the run completes. Items and chances are in the table (patch.sip).
/// </summary>
public sealed class AgeOfDoomRewardTuning
{
    public string LootTable { get; set; }
    public string FirstCompletionLootTable { get; set; }

    // Store and promotional costumes cannot be created in the Drop context; their table uses CashShop.
    public LootContext LootContext { get; set; } = LootContext.Drop;
}

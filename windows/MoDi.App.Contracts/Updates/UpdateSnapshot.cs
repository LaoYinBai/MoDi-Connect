namespace MoDi.App.Contracts;

public sealed record UpdateSnapshot(
    AppEdition Edition,
    UpdateChannel Channel,
    UpdateState State,
    string CurrentVersion,
    string? AvailableVersion,
    double Progress,
    bool CanCheck,
    bool CanApply,
    bool CanRestart,
    bool CanRollback,
    bool CanOpenCommunityWebsite,
    string CapabilityMessage,
    string? ErrorCode,
    string? ErrorMessage,
    string? Decision = null,
    IReadOnlyList<string>? ReleaseNotes = null,
    long? PackageSizeBytes = null,
    bool IsForced = false,
    long CurrentBuild = 0,
    long? AvailableBuild = null);

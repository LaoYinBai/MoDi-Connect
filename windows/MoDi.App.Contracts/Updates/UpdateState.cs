namespace MoDi.App.Contracts;

public enum UpdateState
{
    Idle,
    Checking,
    Available,
    Downloading,
    Building,
    ReadyToRestart,
    Failed,
    RolledBack,
}

using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.State;

// Self-owned metadata crash fixture. Never kills another process or touches real product storage.
if (args.Length != 1 || !Path.IsPathFullyQualified(args[0]) || !File.Exists(Path.Combine(args[0], "probe-only"))) return 2;
using var store = NextCoreStateStore.Open(args[0]);
var peer = PeerId.Parse("fixture.remote");
if (store.GetSnapshot().Recoveries.Count == 0)
{
    store.Remember(peer, "Fixture");
    store.BeginManualRecovery("fixture.connection", peer, TransportProviderId.Parse("test.offline"));
}
var attempt = store.TryReserveAttempt("fixture.connection");
var snapshot = store.GetSnapshot();
Console.WriteLine($"peer={snapshot.LocalPeer}; attempts={snapshot.Recoveries[0].Attempts}; phase={snapshot.Recoveries[0].Phase}; reserved={attempt != null}");
if (attempt == null) return 0;
Environment.Exit(23); // No Dispose/finally/result completion: the next process must retain the spent attempt.
return 99;

namespace MoDi.Protocol.Adapter;

/// <summary>Pairs one owner's policy decision with the exact commit. Temporary grants stay in memory.</summary>
internal sealed class ProtocolHostAdmissionFlow(
    ProtocolHostAdmission admission,
    ProtocolHostSessionState state,
    Func<ProtocolHostAdmission.Request, ProtocolHostGrant?> evaluate,
    Func<ProtocolHostAdmission.Request, Action?> stage,
    Func<ProtocolHostAdmission.Request, Action?>? stageTemporary = null)
{
    private (ProtocolHostAdmission.Request Request, ProtocolHostGrant Grant)? _evaluated;

    internal ProtocolHostReceipt Complete(ReadOnlySpan<byte> output, ulong now)
    {
        var request = admission.Read(output);
        if (now >= request.DeadlineUs) return new(admission.Decline(request, 3));
        if (request.Prepared is not { } prepared)
        {
            if (_evaluated is not null) return new(admission.Decline(request, 1));
            var proposed = evaluate(request)?.Copy();
            if (proposed is null || now >= proposed.DeadlineUs) return new(admission.Decline(request, 1));
            return new(admission.Approve(request, proposed, now), () => _evaluated = (request, proposed));
        }

        var prior = _evaluated;
        _evaluated = null;
        if (prior is not { } decision || !SameEvidence(decision.Request, request) ||
            !decision.Grant.SameAs(prepared) || now >= prepared.DeadlineUs)
            return new(admission.Decline(request, 1));
        Action? confirm = null;
        if (request.Mode == 1)
        {
            confirm = stage(request);
            if (confirm is null) return new(admission.Decline(request, 4));
        }
        else if (request.Mode == 2 && stageTemporary is not null)
        {
            confirm = stageTemporary(request);
            if (confirm is null) return new(admission.Decline(request, 4));
        }
        return new(admission.Approve(request, prepared, now), () => state.AcceptHostCommit(request, confirm));
    }

    private static bool SameEvidence(ProtocolHostAdmission.Request evaluated, ProtocolHostAdmission.Request prepared) =>
        evaluated.Operation != prepared.Operation && evaluated.Entry == prepared.Entry && evaluated.Mode == prepared.Mode &&
        evaluated.Algorithm == prepared.Algorithm &&
        evaluated.LogicalSession.Span.SequenceEqual(prepared.LogicalSession.Span) &&
        evaluated.RemotePeer.Span.SequenceEqual(prepared.RemotePeer.Span) &&
        evaluated.PublicKey.Span.SequenceEqual(prepared.PublicKey.Span) &&
        evaluated.BindingDigest.Span.SequenceEqual(prepared.BindingDigest.Span) &&
        evaluated.MechanismDigest.Span.SequenceEqual(prepared.MechanismDigest.Span);
}

using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace MoDi.Runtime;

/// <summary>Cold streams enter one owned call per enumeration and await the real enumerator disposal.</summary>
internal static class ScopedStreamCall
{
    internal static object Create(object target, MethodInfo method, object?[]? args, Func<IDisposable> enter,
        Action check, CancellationToken stopping, Action<Exception> cleanupFailed) =>
        typeof(ScopedStreamCall).GetMethod(nameof(CreateTyped), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(method.ReturnType.GenericTypeArguments[0]).Invoke(null,
                [target, method, args?.ToArray(), enter, check, stopping, cleanupFailed])!;

    private static IAsyncEnumerable<T> CreateTyped<T>(object target, MethodInfo method, object?[]? args,
        Func<IDisposable> enter, Action check, CancellationToken stopping, Action<Exception> cleanupFailed) =>
        Enumerate<T>(target, method, args, enter, check, stopping, cleanupFailed);

    private static async IAsyncEnumerable<T> Enumerate<T>(object target, MethodInfo method, object?[]? args,
        Func<IDisposable> enter, Action check, CancellationToken stopping, Action<Exception> cleanupFailed,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var call = new ScopedAsyncCall.Invocation(enter(), method, args?.ToArray(), stopping, cancellationToken);
        IAsyncEnumerable<T> source;
        try { source = (IAsyncEnumerable<T>)method.Invoke(target, call.Arguments)!; }
        catch (TargetInvocationException error) when (error.InnerException != null)
        { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
        var iterator = source.GetAsyncEnumerator(call.Token);
        try
        {
            while (await iterator.MoveNextAsync().ConfigureAwait(false)) { check(); yield return iterator.Current; }
        }
        finally
        {
            try { await iterator.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { cleanupFailed(error); throw; }
        }
    }
}

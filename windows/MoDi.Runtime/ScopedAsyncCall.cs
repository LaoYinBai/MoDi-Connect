using System.Reflection;
using System.Runtime.ExceptionServices;

namespace MoDi.Runtime;

/// <summary>Retains each call through actual async completion; contains no business or protocol policy.</summary>
internal static class ScopedAsyncCall
{
    internal static object? Invoke(object target, MethodInfo method, object?[]? arguments,
        Func<IDisposable> enter, Action check, CancellationToken stopping)
    {
        var call = new Invocation(enter(), method, arguments, stopping);
        try
        {
            object? result;
            try { result = method.Invoke(target, call.Arguments); }
            catch (TargetInvocationException error) when (error.InnerException != null)
            { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
            var type = method.ReturnType;
            if (type == typeof(Task)) return Complete((Task)result!, call, check);
            if (type == typeof(ValueTask)) return CompleteValue((ValueTask)result!, call, check);
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
                return typeof(ScopedAsyncCall).GetMethod(nameof(CompleteResult), BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(type.GenericTypeArguments[0]).Invoke(null, [result, call, check]);
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueTask<>))
                return typeof(ScopedAsyncCall).GetMethod(nameof(CompleteValueResult), BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(type.GenericTypeArguments[0]).Invoke(null, [result, call, check]);
            call.Dispose(); return result;
        }
        catch { call.Dispose(); throw; }
    }

    private static async Task Complete(Task operation, Invocation call, Action check)
    { using (call) { await operation.ConfigureAwait(false); check(); } }
    private static async Task<T> CompleteResult<T>(Task<T> operation, Invocation call, Action check)
    { using (call) { var result = await operation.ConfigureAwait(false); check(); return result; } }
    private static async ValueTask CompleteValue(ValueTask operation, Invocation call, Action check)
    { using (call) { await operation.ConfigureAwait(false); check(); } }
    private static async ValueTask<T> CompleteValueResult<T>(ValueTask<T> operation, Invocation call, Action check)
    { using (call) { var result = await operation.ConfigureAwait(false); check(); return result; } }

    internal sealed class Invocation : IDisposable
    {
        private readonly IDisposable _guard;
        private CancellationTokenSource? _linked;
        private int _disposed;
        internal object?[] Arguments { get; }
        internal CancellationToken Token => _linked!.Token;
        internal Invocation(IDisposable guard, MethodInfo method, object?[]? arguments, CancellationToken stopping,
            CancellationToken enumerating = default)
        {
            _guard = guard;
            try
            {
                Arguments = arguments ?? [];
                var parameters = method.GetParameters();
                var positions = Enumerable.Range(0, parameters.Length).Where(i => parameters[i].ParameterType == typeof(CancellationToken)).ToArray();
                _linked = CancellationTokenSource.CreateLinkedTokenSource(positions.Select(i => (CancellationToken)Arguments[i]!).Append(stopping).Append(enumerating).ToArray());
                foreach (var index in positions) Arguments[index] = _linked.Token;
            }
            catch { _linked?.Dispose(); _guard.Dispose(); throw; }
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _linked?.Dispose(); _guard.Dispose();
        }
    }
}

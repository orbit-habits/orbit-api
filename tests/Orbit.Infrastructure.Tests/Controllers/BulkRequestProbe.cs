using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace Orbit.Infrastructure.Tests.Controllers;

internal sealed class BulkRequestProbe
{
    private readonly AsyncLocal<Frame?> _current = new();
    internal Dictionary<string, double> Milliseconds { get; } = [];

    internal T Wrap<T>(object target, Func<MethodInfo, string?> phase) where T : class
    {
        var proxy = DispatchProxy.Create<T, TimedPort<T>>();
        ((TimedPort<T>)(object)proxy).Bind(target, this, phase);
        return proxy;
    }

    private async Task<T> Measure<T>(string phase, Func<Task<T>> operation)
    {
        var parent = _current.Value;
        var frame = new Frame();
        _current.Value = frame;
        var start = Stopwatch.GetTimestamp();
        try { return await operation(); }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Milliseconds[phase] = Milliseconds.GetValueOrDefault(phase) + elapsed - frame.Children;
            if (parent is not null) parent.Children += elapsed;
            _current.Value = parent;
        }
    }

    private sealed class Frame { internal double Children; }

    private sealed record PortBinding(object Target, BulkRequestProbe Probe, Func<MethodInfo, string?> Phase);

    internal class TimedPort<T> : DispatchProxy where T : class
    {
        private PortBinding? _binding;

        internal void Bind(object target, BulkRequestProbe probe, Func<MethodInfo, string?> phase) =>
            _binding = new PortBinding(target, probe, phase);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var method = targetMethod ?? throw new ArgumentNullException(nameof(targetMethod));
            var binding = _binding ?? throw new InvalidOperationException("TimedPort is not bound.");
            object? Call()
            {
                try { return method.Invoke(binding.Target, args); }
                catch (TargetInvocationException error) when (error.InnerException is not null)
                {
                    ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                    throw;
                }
            }
            var phase = binding.Phase(method);
            if (phase is null) return Call();
            if (method.ReturnType == typeof(Task))
                return binding.Probe.Measure(phase, async () => { await (Task)Call()!; return true; });
            return typeof(TimedPort<T>).GetMethod(nameof(MeasureResult), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(method.ReturnType.GenericTypeArguments.Single())
                .Invoke(null, [binding.Probe, phase, (Func<object?>)Call]);
        }

        private static Task<TResult> MeasureResult<TResult>(BulkRequestProbe probe, string phase, Func<object?> call) =>
            probe.Measure(phase, () => (Task<TResult>)call()!);
    }
}

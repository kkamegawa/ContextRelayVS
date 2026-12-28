using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ContextRelay.Core.Tests.ToolWindows;

/// <summary>
/// Creates the <c>ContextRelayHost.gate</c> semaphore for a host loaded from the extension build output.
/// The extension assembly is loaded by reflection, so its <c>ReentrantSemaphore</c> type cannot be
/// referenced directly and is resolved from the field's declared type instead.
/// </summary>
internal sealed class ReflectedHostGate : IDisposable, IAsyncDisposable
{
    private static readonly TimeSpan ReleaseTimeout = TimeSpan.FromSeconds(10);

    private readonly MethodInfo executeAsync;
    private TaskCompletionSource<bool>? release;
    private Task? holding;

    private ReflectedHostGate(Type hostType)
    {
        var gateField = hostType.GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{hostType.FullName} no longer declares a 'gate' field.");

        // ReentrantSemaphore.Create(int initialCount, JoinableTaskContext? joinableTaskContext, ReentrancyMode mode)
        var create = Array.Find(gateField.FieldType.GetMethods(BindingFlags.Public | BindingFlags.Static), method =>
        {
            var parameters = method.GetParameters();
            return method.Name == "Create"
                && parameters.Length == 3
                && parameters[0].ParameterType == typeof(int)
                && parameters[2].ParameterType.IsEnum;
        }) ?? throw new InvalidOperationException(
            $"{gateField.FieldType.FullName} has no Create(int, JoinableTaskContext, ReentrancyMode) factory.");

        // NotRecognized mirrors the host: a reentrant call waits like SemaphoreSlim did, so the test
        // exercises the same blocking behavior that production code relies on.
        var mode = Enum.Parse(create.GetParameters()[2].ParameterType, "NotRecognized");
        Value = create.Invoke(null, new object?[] { 1, null, mode })
            ?? throw new InvalidOperationException("ReentrantSemaphore.Create returned null.");
        executeAsync = Value.GetType().GetMethod("ExecuteAsync", new[] { typeof(Func<Task>), typeof(CancellationToken) })
            ?? throw new InvalidOperationException(
                $"{Value.GetType().FullName} has no ExecuteAsync(Func<Task>, CancellationToken) overload.");
    }

    public object Value { get; }

    public static ReflectedHostGate Create(Type hostType) => new(hostType);

    public Task ExecuteAsync(Func<Task> action, CancellationToken token) =>
        (Task)executeAsync.Invoke(Value, new object[] { action, token })!;

    /// <summary>
    /// Creates a gate and holds its only slot until the returned instance is disposed, so a request that
    /// waits on the gate stays in flight. Waiters must be cancelled before disposal: releasing the slot
    /// lets a waiter that is still queued run against the bare, uninitialized host.
    /// </summary>
    public static async Task<ReflectedHostGate> HoldAsync(Type hostType)
    {
        var gate = Create(hostType);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.release = releaseSignal;
        try
        {
            Func<Task> hold = async () =>
            {
                entered.TrySetResult(true);
                await releaseSignal.Task.ConfigureAwait(false);
            };
            gate.holding = gate.ExecuteAsync(hold, CancellationToken.None);
            var completed = await Task.WhenAny(entered.Task, gate.holding).WaitAsync(TestContext.Current.CancellationToken);
            if (completed == gate.holding)
            {
                await gate.holding;
                throw new InvalidOperationException("The host gate was released before the test started.");
            }

            return gate;
        }
        catch
        {
            await gate.DisposeAsync();
            throw;
        }
    }

    public void Dispose() => ((IDisposable)Value).Dispose();

    public async ValueTask DisposeAsync()
    {
        release?.TrySetResult(true);
        try
        {
            if (holding is not null)
            {
                // Bounded so a gate that never releases fails the test instead of hanging the run.
                await holding.WaitAsync(ReleaseTimeout).ConfigureAwait(false);
            }
        }
        finally
        {
            Dispose();
        }
    }
}

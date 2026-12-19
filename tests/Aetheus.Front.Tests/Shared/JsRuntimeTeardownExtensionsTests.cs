// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Tests.TestDoubles;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace Aetheus.Front.Tests.Shared;

/// <summary>
/// JS released while a component is disposed: a runtime already gone, a cancelled call, or (when the
/// caller says so) an element that unmounted first is ordinary teardown with a Debug line; any other JS
/// failure propagates.
/// </summary>
public sealed class JsRuntimeTeardownExtensionsTests
{
    public static TheoryData<string, bool> OrdinaryTeardown() => new()
    {
        { "disconnected", false },
        { "cancelled", false },
        { "disconnected", true },
        { "element-gone", true },
    };

    [Theory]
    [MemberData(nameof(OrdinaryTeardown))]
    public async Task Teardown_ThatMeetsAnOrdinaryFailure_IsLoggedAtDebug(string failure, bool elementMayBeGone)
    {
        var log = new RecordingLogger();
        var js = new FailingJsRuntime(Failure(failure));

        await js.InvokeVoidOnTeardownAsync(log, elementMayBeGone, "Aetheus.release", 7);

        var line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Debug, line.Level);
        Assert.Contains("Aetheus.release", line.Message, StringComparison.Ordinal);
        Assert.Equal(["Aetheus.release"], js.Calls);
    }

    [Fact]
    public async Task Teardown_JsException_WhenTheElementCannotBeGone_Propagates()
    {
        var log = new RecordingLogger();

        await Assert.ThrowsAsync<JSException>(() =>
            new FailingJsRuntime(Failure("element-gone")).InvokeVoidOnTeardownAsync(log, elementMayBeGone: false, "Aetheus.release").AsTask());
        Assert.Empty(log.Entries);
    }

    [Fact]
    public async Task Teardown_AnyOtherFailure_Propagates()
    {
        var log = new RecordingLogger();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new FailingJsRuntime(new InvalidOperationException("bug")).InvokeVoidOnTeardownAsync(log, elementMayBeGone: true, "Aetheus.release").AsTask());
        Assert.Empty(log.Entries);
    }

    [Fact]
    public async Task Teardown_ThatSucceeds_LogsNothing()
    {
        var log = new RecordingLogger();
        var js = new FailingJsRuntime(null);

        await js.InvokeVoidOnTeardownAsync(log, elementMayBeGone: false, "Aetheus.release");

        Assert.Equal(["Aetheus.release"], js.Calls);
        Assert.Empty(log.Entries);
    }

    private static Exception Failure(string name) => name switch
    {
        "disconnected" => new JSDisconnectedException("the circuit is gone"),
        "cancelled" => new TaskCanceledException("cancelled with the runtime"),
        "element-gone" => new JSException("Cannot read properties of null"),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "unknown failure"),
    };

    /// <summary>Records each call and fails it with the given exception (or succeeds when none).</summary>
    private sealed class FailingJsRuntime(Exception? failure) : IJSRuntime
    {
        public List<string> Calls { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            Calls.Add(identifier);
            return failure is null ? ValueTask.FromResult(default(TValue)!) : ValueTask.FromException<TValue>(failure);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }
}

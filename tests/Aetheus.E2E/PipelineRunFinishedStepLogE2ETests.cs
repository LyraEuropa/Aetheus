// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Playwright;

namespace Aetheus.E2E;

/// <summary>R-21: a finished step shows every line of its log, the last one included, on a cold load and after the
/// reader clicks from one step to another (the production case: the tail, with the error, was virtualized away).</summary>
[Category("E2E")]
[Category("Pipelines")]
[NonParallelizable]
public sealed class PipelineRunFinishedStepLogE2ETests : E2ETestBase
{
    private const int BuildTaskId = 987656;
    private const int PromoteTaskId = 987655;
    private const int BuildLines = 51;
    private const int PromoteLines = 89;
    private const string PromoteLastMessage = "error NETSDK1045: the current SDK does not support the target";

    protected override bool ShareBrowserContextAcrossTests => true;

    // Side by side and stacked layouts, at full speed and on a CPU six times slower (a slow machine reads and
    // draws the log later than a fast one).
    [TestCase(1280, 800, 1)]
    [TestCase(1000, 800, 6)]
    public async Task FinishedStep_OnAColdLoadAndAfterClickingBetweenSteps_RendersItsLastLineInTheVisibleTail(int width, int height, int cpuSlowdown)
    {
        await ServeRunWithTwoFinishedStepsAsync();
        await Page.SetViewportSizeAsync(width, height);
        // The application boots at full speed: under a six times slower CPU the WebAssembly start alone outlasted the
        // navigation's ready wait on the QA host (candidate #361). The slowdown then applies to what this test proves:
        // the run page opened on the failed step, first rendered from cold, then the clicks between steps.
        await NavigateToAsync("/pipelines");
        var cdp = await Page.Context.NewCDPSessionAsync(Page);
        await cdp.SendAsync("Emulation.setCPUThrottlingRate", new Dictionary<string, object> { ["rate"] = cpuSlowdown });
        await NavigateInsideTheApplicationAsync($"/pipelines/runs/1?tab=logs&step={PromoteTaskId}");

        var terminal = Page.Locator(".run-split-logs .run-logs-terminal");
        await Expect(terminal.Locator(".run-log-line").First).ToBeVisibleAsync(new() { Timeout = 90000 });

        await AssertTailVisibleAsync(terminal, "NETSDK1045", "cold load of the failed step");

        await Page.Locator(".run-tl-row[title='Build']").ClickAsync();
        await AssertTailVisibleAsync(terminal, $"log line {BuildLines}", "Build step clicked");

        await Page.Locator(".run-tl-row[title='Promote']").ClickAsync();
        await AssertTailVisibleAsync(terminal, "NETSDK1045", "Promote step clicked again");
    }

    private async Task ServeRunWithTwoFinishedStepsAsync()
    {
        await Page.RouteAsync("**/api/pipelines/runs/1", async route =>
        {
            var response = await route.FetchAsync();
            var run = JsonNode.Parse(await response.TextAsync())!.AsObject();
            var finishedAt = DateTime.UtcNow;
            run["status"] = "Failed";
            run["completedAt"] = finishedAt;
            run["steps"] = new JsonArray(
                Step(BuildTaskId, "Build", "Success", finishedAt),
                Step(PromoteTaskId, "Promote", "Failed", finishedAt));
            await route.FulfillAsync(new() { Response = response, Body = run.ToJsonString() });
        });
        await ServeLogAsync(BuildTaskId, BuildLines, lastMessage: null);
        await ServeLogAsync(PromoteTaskId, PromoteLines, PromoteLastMessage);
    }

    private static JsonObject Step(int taskId, string stage, string status, DateTime finishedAt) => new()
    {
        ["id"] = taskId,
        ["stageName"] = stage,
        ["stepName"] = stage,
        ["status"] = status,
        ["taskId"] = taskId,
        ["startedAt"] = finishedAt.AddMinutes(-1),
        ["completedAt"] = finishedAt
    };

    private Task ServeLogAsync(int taskId, int lineCount, string? lastMessage) =>
        Page.RouteAsync(url => new Uri(url).AbsolutePath.EndsWith($"/api/logs/task/{taskId}", StringComparison.Ordinal), async route =>
        {
            // Real output: some lines coloured (ANSI) and wider than the terminal, and the read takes a moment.
            await Task.Delay(250);
            await route.FulfillAsync(new()
            {
                Status = 200,
                ContentType = "application/json",
                Body = JsonSerializer.Serialize(Enumerable.Range(1, lineCount).Select(line => new
                {
                    id = (taskId * 1000) + line,
                    taskId,
                    level = lastMessage is not null && line == lineCount ? "Error" : "Info",
                    message = lastMessage is not null && line == lineCount
                        ? lastMessage
                        : line % 3 == 0
                            ? $"\u001b[36mlog line {line}\u001b[0m " + new string('x', 260)
                            : $"log line {line}",
                    timestamp = DateTime.UtcNow
                }))
            });
        });

    /// <summary>The state is read until it settles, so a failure says what the terminal held.</summary>
    private static async Task AssertTailVisibleAsync(ILocator terminal, string lastLineText, string moment)
    {
        var measure = $$"""
            element => {
                const lines = [...element.querySelectorAll('.run-log-line')];
                const line = lines.find(l => l.textContent.includes('{{lastLineText}}'));
                const box = element.getBoundingClientRect();
                const nums = lines.map(l => Number(l.querySelector('.run-log-num')?.textContent));
                return {
                    scrollTop: element.scrollTop, scrollHeight: element.scrollHeight, clientHeight: element.clientHeight,
                    rendered: lines.length, first: Math.min(...nums), last: Math.max(...nums),
                    lastLineRendered: !!line, lastLineBelowViewportBy: line ? line.getBoundingClientRect().bottom - box.bottom : null,
                    rowHeight: lines[0]?.getBoundingClientRect().height,
                    watchedViewportIsTerminal: (() => {
                        const root = element.querySelector('.aetheus-vlist');
                        const watched = root && window.Aetheus._virtualLists.get(root);
                        return watched ? watched.viewport === element : null;
                    })()
                };
            }
            """;
        var deadline = DateTime.UtcNow.AddSeconds(20);
        JsonElement state;
        do
        {
            await Task.Delay(500);
            state = await terminal.EvaluateAsync<JsonElement>(measure);
        }
        while (DateTime.UtcNow < deadline && !IsTailVisible(state));

        TestContext.Out.WriteLine($"[R-21] {moment}: {state}");
        Assert.That(IsTailVisible(state), Is.True, $"{moment}: the last line of the log must be rendered inside the visible part of the terminal: {state}");
    }

    private static bool IsTailVisible(JsonElement state) =>
        state.GetProperty("lastLineRendered").GetBoolean()
        && state.GetProperty("lastLineBelowViewportBy").ValueKind == JsonValueKind.Number
        && state.GetProperty("lastLineBelowViewportBy").GetDouble() <= 1;
}

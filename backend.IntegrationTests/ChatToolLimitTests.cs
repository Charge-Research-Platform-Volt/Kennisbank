using KnowledgeBank.IntegrationTests.Infrastructure;
using KnowledgeBank.Models;
using KnowledgeBank.Services.AI;
using Microsoft.Extensions.DependencyInjection;

namespace KnowledgeBank.IntegrationTests;

/// <summary>
/// The chat's tool loop has safety nets (rounds, tool calls, context growth) that a normal turn never reaches. When one
/// is hit, the turn goes to a final round that keeps the tools in the request but can't call them, so it still ends
/// with an answer. A scripted Mistral that keeps asking for tools plays the turn that has gone wrong.
/// </summary>
[Collection(KennisbankCollection.Name)]
public class ChatToolLimitTests(KennisbankFixture fixture)
{
    [Fact]
    public async Task TooManyToolCalls_EndInAFinalRoundWithoutTools_ThatStillAnswers()
    {
        string marker = NewMarker();
        ScriptedChat chat = fixture.Ai.ScriptChat(marker, toolCallsPerRound: 10);

        (string answer, ChatTurnStats stats) = await RunTurnAsync(marker);

        Assert.Equal(ScriptedChat.FinalAnswer, answer);
        Assert.Equal("tool calls", stats.LimitHit);
        // 5 rounds of 10 calls use up the 50, then the answer
        Assert.Equal(6, stats.Rounds);
        Assert.Equal(50, stats.ToolCalls);
        AssertOnlyTheLastRequestForbidsTools(chat, stats);
    }

    [Fact]
    public async Task TooManyRounds_EndInAFinalRoundWithoutTools_ThatStillAnswers()
    {
        string marker = NewMarker();
        ScriptedChat chat = fixture.Ai.ScriptChat(marker, toolCallsPerRound: 1);

        (string answer, ChatTurnStats stats) = await RunTurnAsync(marker);

        Assert.Equal(ScriptedChat.FinalAnswer, answer);
        Assert.Equal("rounds", stats.LimitHit);
        // 14 rounds with tools, then the answer
        Assert.Equal(15, stats.Rounds);
        AssertOnlyTheLastRequestForbidsTools(chat, stats);
    }

    [Fact]
    public async Task AContextGrowingPastTheCeiling_EndsInAFinalRoundWithoutTools_ThatStillAnswers()
    {
        string marker = NewMarker();
        ScriptedChat chat = fixture.Ai.ScriptChat(marker, toolCallsPerRound: 1, promptTokensGrowthPerRound: 100_000);

        (string answer, ChatTurnStats stats) = await RunTurnAsync(marker);

        Assert.Equal(ScriptedChat.FinalAnswer, answer);
        Assert.Equal("context", stats.LimitHit);
        // The third round's prompt is 200k tokens past the first, over the 150k ceiling; then the answer
        Assert.Equal(4, stats.Rounds);
        AssertOnlyTheLastRequestForbidsTools(chat, stats);
    }

    /// <summary>Tools stay in every request, so the prompt cache holds, but only the final round says tool_choice "none"</summary>
    private static void AssertOnlyTheLastRequestForbidsTools(ScriptedChat chat, ChatTurnStats stats)
    {
        Assert.Equal(stats.Rounds, chat.Requests.Count);
        Assert.All(chat.Requests, body => Assert.Contains("\"tools\":", body));
        Assert.All(chat.Requests[..^1], body => Assert.DoesNotContain("tool_choice", body));
        Assert.Contains("\"tool_choice\":\"none\"", chat.Requests[^1]);
    }

    private async Task<(string Answer, ChatTurnStats Stats)> RunTurnAsync(string marker)
    {
        using IServiceScope scope = fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ChatOrchestrationService>()
            .RunEvalTurnAsync($"Tell me everything ({marker})", [], modelOverride: null, CancellationToken.None);
    }

    private static string NewMarker() => "scripted-chat-" + Guid.NewGuid().ToString("N");
}

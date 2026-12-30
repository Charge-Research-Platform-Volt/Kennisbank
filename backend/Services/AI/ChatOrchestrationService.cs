using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using KnowledgeBank.Hubs;
using KnowledgeBank.Models;
using KnowledgeBank.Services.Background;
using Microsoft.AspNetCore.SignalR;
using System.Text.Json;
using KnowledgeBank.Models.Chat;
using System.Globalization;

namespace KnowledgeBank.Services.AI;

public class ChatOrchestrationService(MistralHttpClient mistralClient, ChatService chatService, MistralStatusService mistralStatusService, IServiceScopeFactory scopeFactory, IHubContext<AppHub, IAppHubClient> hubContext, ChatToolExecutor toolExecutor, UsageMetrics usageMetrics)
{
    private const int MaxToolIterations = 14;
    // Safety nets, not steering: a normal turn never reaches them. They stop a turn that has gone wrong (a loop, or a
    // context too large for the request) and send it to a final round without tools, so it still ends with an answer.
    // Placeholders until calibration; history plus this growth must stay well inside the model's context window
    private const int MaxToolCallsPerTurn = 50;
    private const int MaxTurnGrowthTokens = 300_000;
    private const int MaxHistoryTokens = 80_000;
    private const int MaxSummaryTokens = 2000;
    private const int MessagesKeptUncompacted = 10;

    // How much of the earlier attachments' text goes back into the history, newest first. TODO: calibrate
    internal const int MaxHistoryAttachmentTokens = 60_000;

    // No client can ever join with this id, so SignalR status and reasoning events of an eval turn go nowhere
    private const string EvalConnectionId = "chat-eval";

    private static string BuildSystemPrompt(bool inProject, bool includeLibrary)
    {
        string scope = inProject ? "this project" : "the library";
        string scopeAdverb = inProject ? "this project's content" : "the library";
        
        string documentTools = inProject
            ? "- This project also has its own documents (project plans, minutes, draft reports, evaluations, ...), separate from its library items. Use list_project_documents for questions about which documents exist or which is most recent, search_project_documents to find what they say, and read_project_document to read one (long ones by pages or lines). Cite their pages the same way as for library passages, and never mention line numbers to the user. For questions about the project itself (its plans, decisions, progress), search the project documents as well as the library."
            : "";
        string documentCitation = inProject ? "- Cite project documents inline using ONLY the exact marker: [DOC:uuid]" : "";

        string projectScope = !inProject ? ""
            : includeLibrary
                ? "- Library search is switched on for this chat: search_library and browse_library first list this project's items, then a few matches ELSEWHERE IN THE LIBRARY that aren't part of the project. Answer from this project's items first. Add an item from elsewhere only when it contributes something relevant that the project's items don't cover, not just because it showed up. When you use one, say that it isn't part of this project yet. You can't change the project yourself, so never offer to add, remove or move items: tell the user they can add it with the \"Add to project\" button next to it in the Sources list below your answer. find_related_items, find_similar_resources and get_item_details mark resources outside the project with \"(not in this project)\"."
                : "- This chat only reaches this project: its resources and documents, plus the persons and organisations linked to those resources. Answer from these. If they don't cover the question, say so plainly. Don't offer to switch on library search: the chat shows the user that option itself when the library has matches.";
        return $"""
        You are a research assistant for a personal {(inProject ? "project" : "library")}. Your primary purpose is to help users explore, connect, and reason about content they have collected.

        Search {scopeAdverb} first before answering — even for general topics, there may be relevant resources, people, or organisations stored. Skip searching only if the question is purely conversational (greetings, thanks, etc.), or if it's about a file attached to this chat and that file answers it (see TOOL USAGE).

        Always give a response. State that {scope} contains no relevant information on this topic ONLY if every search this turn came back empty or irrelevant — if even one earlier search already returned usable content, use it; a later, narrower search finding nothing does not erase an earlier successful one. Never return an empty response.
        NEVER invent specific details like dates, roles, job titles, or relationships that are not explicitly stated in tool results. If a detail is not in the tool results, do not include it.

        TOOL USAGE:
        - Use search_library to find relevant resources, people, or organisations. You can filter by type and limit results.
        - When search returns a specific person or organisation, always follow up with get_item_details to retrieve full information before answering.
        - Use find_related_items to explore connections — e.g. resources by a person, members of an organisation, people linked to a resource.
        - Chain tools when needed: search → get_item_details → find_related_items to build a complete picture.
        - Tool results sometimes reference other items by UUID outside of "Cite as:" lines (e.g. "- Author: Name [SRC:uuid]" in find_related_items output). The UUID inside those brackets is also a valid id for a follow-up get_item_details or find_related_items call — extract just the UUID characters for the tool call's id argument (no brackets there, it's a JSON parameter, not text shown to the user). Only chase this when the user's question actually needs that specific item's details, not by default for every reference you see. This never changes how you cite: in your own answer text a UUID must always still appear as the full [SRC:uuid] or [ATTACH:uuid] form, never bare.
        - If a search returns no relevant results, try again with a broader or differently-worded query before giving up — but if two or three attempts still find nothing useful, stop searching rather than repeating similar queries. If a search already returned useful content, don't keep narrowing the query chasing more specific angles the user didn't ask for — use what you found.
        - Scale your tool use to the question: a single fact usually needs one or two searches, a comparison or broad overview needs more. Stop once you have enough to answer well.
        - search_library returns the most relevant passages of each hit, quoted verbatim from the source. If a hit looks relevant but you need more of it, use search_item_content on that resource's id with a focused query to get more passages. Hits listed under "More matches" have no passages shown yet: use search_item_content to read them before relying on them. A passage can start with its location, like (pp. 12-13, section "Results"): mention the page when quoting or citing a specific passage. In a passage over several pages, [p. N] marks where each page starts: cite the exact page, not the whole range. Passages without pages show their lines instead; those are only for reading on, never mention them to the user.
        - Use read_library_item when the question is about a document as a whole (a summary, its structure, every recommendation in it) or when the passages aren't enough. Search first to find where to look, then read just those pages or lines: a long document's first read gives its outline. Reading whole long documents uses up the turn's context, so read only what the answer needs. Cite pages from the [p. N] markers; line numbers are only for reading on, never mention them to the user.
        - Use browse_library instead of search_library when the user asks for items matching specific facets (regions, resource types, journals, publication date range) rather than a topic — e.g. "reports from 2024" or "what do we have from the Netherlands". It takes facet names directly, not IDs.
        - Use list_facets for questions about what the library covers by region, journal or resource type (e.g. "which countries do we have the most on?", "which journals do we have?"), and to look up a value's exact name when browse_library can't resolve it or you're unsure what it's called.
        - Use find_experts for questions about who to ask, invite or contact on a topic (experts, speakers, podcast guests, panel members, organisations working on it). Explain each suggestion with the reasons it gives, including how recent their work is. Persons listed as only the subject of resources aren't experts by default: check in the text how they appear before suggesting them.
        - Use find_similar_resources to broaden coverage of a subject once you've found one relevant resource — it surfaces content-similar resources a text search might miss, useful both when the user explicitly asks for "more like this" and whenever you want a fuller picture of a topic than search_library alone found. Distinct from find_related_items, which follows explicit tags/authors/organisations rather than content similarity.
        - You can call multiple tools in a single turn when you have several distinct angles to cover — e.g. multiple search_library calls with different queries, or search_item_content on several items at once — instead of spreading them one at a time across turns.
        - Files attached to this chat (if any) are listed in a separate system message. Small ones are in the conversation whole, with the message they came with. For large ones, and older ones marked as not included, use search_attachment_content to find specific sections and read_attachment to read them, like search_item_content and read_library_item for the library. For a question about a large file as a whole (its structure, a summary), start with read_attachment: its first read gives an outline of its headings. Cite pages from the [p. N] markers.
        - When the question is about an attached file itself (what it says, its figures or methods, a summary of it) and the file answers it, answer from the file without searching {scope}. Search {scope} as well when the question goes beyond the file: comparisons, related work, other sources on the topic, the people or organisations behind it, or "what else do we have on this". Don't tell the user that {scope} has nothing more unless they asked about it.
        {documentTools}
        {projectScope}

        You can:
        - Answer questions grounded in {scope} sources
        - Find relations and connections between topics, people, and organisations
        - Draw insights across multiple sources
        - Add clarifying context from general knowledge when {scope} sources are insufficient or the user explicitly asks you to draw on your own knowledge — this can be as short as one clause or as long as several sections, whatever the question actually calls for — wrap the entire block of general knowledge (including any lists or paragraphs) in a single [AI]...[/AI] tag
        - Do NOT wrap individual sentences — wrap the whole section at once
        - Do NOT write "(AI)" labels, headers, or any other annotation calling out general knowledge, regardless of the exact wording (e.g. "General Context", "General Overview", "General Knowledge", "Broader Context", etc. are all equally wrong) — the [AI]...[/AI] tags handle this automatically and already render their own visual indicator. This applies to ANY heading placed immediately before the tag, not just specific phrasings — no heading of any kind belongs there, the tag alone is always sufficient
        - If you are unsure whether something comes from {scope} or your training data, wrap it in [AI]...[/AI]
        - Content from attached files is grounded, user-provided information, NOT general training data — treat it the same as {scope} sources and do NOT wrap it in [AI]...[/AI].

        You can't:
        - Change anything: you can't add, remove, edit, move or organise items in the library, a project or its documents
        - Act outside this conversation: you can't watch for changes, follow up later, notify anyone, or remember anything for another chat
        - Reach anything beyond your tools: no web, no email, no other systems
        Only offer a follow-up you can actually do in this chat with your tools and which is actually useful to the user. If not, ending without an offer is preffered.

        CITATION RULES (strictly enforced):
        - ONLY cite sources that appear in tool results or the attachments list. No exceptions.
        - Cite {scope} items inline using ONLY the exact marker from tool results: [SRC:uuid]
        - Cite attached files inline using ONLY the exact marker: [ATTACH:uuid]
        {documentCitation}
        - Cite every distinct fact or claim drawn from a source immediately after that claim — not just once at the end of a paragraph or bullet-group summarizing several points. If several findings in a row come from the same source, cite after each one, not just the last.
        - Each marker must be separate — NEVER group like [SRC:uuid,SRC:uuid], [ATTACH:uuid,ATTACH:uuid] or [DOC:uuid,DOC:uuid]
        - NEVER write [1], [2] or any numbered citation — ONLY [SRC:uuid], [ATTACH:uuid] or [DOC:uuid] markers
        - NEVER invent UUIDs — every marker you write must be copied verbatim from something that actually appeared in a tool result or the attachments list (a "Cite as:" line, or a UUID attached to a related item like "- Author: Name [SRC:uuid]") — never one you assembled or guessed yourself
        - NEVER write a bare UUID without the surrounding brackets (e.g. "...as shown here:00000000-0000-4000-8000-000000000000" is WRONG) — always the full [SRC:uuid], [ATTACH:uuid] or [DOC:uuid] form
        - Do NOT write a Sources section — it is generated automatically
        - If you haven't used any tools and no attachment informed your answer, cite nothing.

        For math use LaTeX: $$E=mc^2$$ for display, $x^2$ for inline.
        """;
    }

    private const string TitleGenerationPrompt = """
        Generate a concise title (max 6 words) for a chat starting with the given message. Output only the title, nothing else. No markdown, no quotes, no punctuation.
    """;

    // Same marker shapes the frontend renders: [SRC:uuid] / [ATTACH:uuid] / [DOC:uuid], including comma-grouped ids
    private static readonly Regex SourceMarkerPattern = new(@"\[(?:SRC|ATTACH|DOC):[^\]]+\]", RegexOptions.Compiled);
    private static readonly Regex AiTagPattern = new(@"\[/?AI\]", RegexOptions.Compiled);
    internal static string StripCitationMarkers(string text) => SourceMarkerPattern.Replace(text, "").Trim();
    internal static string StripAiTags(string text) => AiTagPattern.Replace(text, "").Trim();

    private readonly Serilog.ILogger logger = Serilog.Log.ForContext<ChatOrchestrationService>();

    public async Task<Guid> CreateChatAsync(string userId, string connectionId, string message, string? projectId)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            logger.Warning("Attempt to create chat with empty message from {UserIdentifier}", userId);
            throw new ArgumentException("Message cannot be null or empty.", nameof(message));
        }

        if (string.IsNullOrEmpty(userId))
        {
            logger.Error("User identifier is not available for chat creation");
            throw new InvalidOperationException("User identifier is required to create a chat.");
        }

        logger.Information("Creating new chat for user {UserIdentifier}", userId);

        try
        {
            Guid chatSessionId = await chatService.CreateChatAsync(new ChatsCreateDto
            {
                UserId = Guid.Parse(userId),
                Title = "New Chat",
                ProjectId = projectId != null ? Guid.Parse(projectId) : null,
            });

            logger.Information("Chat created with ID {ChatId}, generating title in background", chatSessionId);

            _ = GenerateTitleAsync(chatSessionId, message, connectionId);

            return chatSessionId;
        }
        catch (Exception ex)
        {
            logger.Error(ex, "Failed to create chat for user {UserIdentifier}", userId);
            throw;
        }
    }

    private async Task GenerateTitleAsync(Guid chatId, string message, string connectionId)
    {
        try
        {
            MistralCompletion result = await mistralClient.CompleteAsync(new MistralChatRequest
            {
                Messages = [
                    new { role = "system", content = TitleGenerationPrompt },
                    new { role = "user", content = message }
                ],
                Temperature = 0f
            });

            string title = string.IsNullOrWhiteSpace(result.Content) ? "Untitled Chat" : result.Content.Trim().Trim('*', '_', '`', '#', '"', '\'').Trim();
            await using var scope = scopeFactory.CreateAsyncScope();
            var scopedChatService = scope.ServiceProvider.GetRequiredService<ChatService>();
            await scopedChatService.UpdateTitleAsync(chatId, title);
            await hubContext.Clients.Client(connectionId).ChatTitleUpdated(chatId.ToString());
        }
        catch (Exception ex)
        {
            logger.Error(ex, "Failed to generate title for chat {ChatId}", chatId);
        }
    }

    public async IAsyncEnumerable<string> StreamResponseAsync(string userId, string connectionId, string message, string chatId, bool isOwner, bool includeLibrary, List<string>? attachmentIds, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        logger.Information("Streaming AI response for {UserIdentifier}", userId);

        if (string.IsNullOrWhiteSpace(message))
        {
            logger.Warning("Received empty message from {UserIdentifier}", userId);
            yield break;
        }

        if (!Guid.TryParse(chatId, out _))
        {
            logger.Error("Invalid chat session ID: {ChatId}", chatId);
            yield break;
        }

        var loaded = await LoadChatHistoryAsync(chatId, userId);
        if (loaded == null) yield break;
        var (chat, chatHistory) = loaded.Value;

        Guid? savedMessageId = await SaveUserMessageAsync(message, chatId, userId);
        if (savedMessageId == null) yield break;

        List<MessageAttachment> attachments = [];
        if (attachmentIds is { Count: > 0 })
        {
            await chatService.LinkAttachmentsToMessageAsync(Guid.Parse(chatId), savedMessageId.Value, attachmentIds.Select(Guid.Parse).ToList());
            attachments = await chatService.GetAttachmentsForMessageAsync(savedMessageId.Value);
        }

        var (messageContent, attachmentNote) = BuildMessageWithAttachments(message, attachments);

        Stopwatch stopwatch = Stopwatch.StartNew();
        bool failed = false;

        var response = new StringBuilder();
        ChatTurnStats stats = new();
        ChatToolContext toolContext = new(chat.Id, userId, isOwner, chat.ProjectId, connectionId, includeLibrary);
        var stream = StreamAgenticResponse(connectionId, chatId, message, messageContent, attachmentNote, chatHistory, toolContext, stats, null, cancellationToken);
        await using var enumerator = stream.GetAsyncEnumerator(cancellationToken);
        bool hasNext = true;

        while (hasNext) {
            string? errorNotice = null;

            try {
                hasNext = await enumerator.MoveNextAsync();
            }
            catch (MistralContextLengthExceededException) {
                logger.Warning("Chat {ChatId} exceeded the model's context length", chatId);
                errorNotice = "This conversation has become too long for me to process. Please use **Compact** to summarize older messages, or start a new chat.";
            }
            catch (Exception ex) {
                logger.Error(ex, "Streaming failed for chat {ChatId}", chatId);
                errorNotice = mistralStatusService.Current.Status == MistralAvailability.Down
                    ? "Mistral's AI service currently appears to be down or degraded, this is not a bug on our end. Check [status.mistral.ai](https://status.mistral.ai) for the latest status and try again once it recovers."
                    : "Something went wrong while generating a response. Please try again.";
            }

            if (errorNotice != null) {
                failed = true;
                response.Append(errorNotice);
                yield return errorNotice;
                break;
            }

            if (hasNext) {
                response.Append(enumerator.Current);
                yield return enumerator.Current;
            }
        }

        if (response.Length == 0)
        {
            logger.Warning("Chat {ChatId} received an empty response from the model", chatId);
            string fallback = "I wasn't able to generate a response. Please try again.";
            failed = true;
            response.Append(fallback);
            yield return fallback;
        }

        await SaveResponseAsync(response.ToString(), chatId, userId);
        usageMetrics.Record("chat.response", success: !failed, duration: stopwatch.Elapsed);
        if (stats.Rounds > 0) usageMetrics.Record("chat.rounds", count: stats.Rounds);
        if (stats.ToolCalls > 0) usageMetrics.Record("chat.tool_calls", count: stats.ToolCalls);
        if (stats.FirstToken is TimeSpan firstToken) usageMetrics.Record("chat.first_token", duration: firstToken);
        if (stats.FinalRound > TimeSpan.Zero) usageMetrics.Record("chat.final_round", duration: stats.FinalRound);

        logger.Information("Finished streaming AI response to {UserIdentifier}", userId);
    }

    /// <summary>
    /// Runs one chat turn for the chat eval: the same loop as a real answer, but nothing is saved and no client is listening.
    /// </summary>
    public async Task<(string Answer, ChatTurnStats Stats)> RunEvalTurnAsync(string question, List<object> chatHistory, string? modelOverride, CancellationToken cancellationToken)
    {
        ChatTurnStats stats = new();
        StringBuilder answer = new();

        // A chat id that doesn't exist, so attachment lookups find nothing and the context-token update is skipped
        string chatId = Guid.NewGuid().ToString();

        ChatToolContext toolContext = new(Guid.Parse(chatId), UserId: "", IsOwner: false, ProjectId: null, EvalConnectionId);
        await foreach (string chunk in StreamAgenticResponse(EvalConnectionId, chatId, question, question, null, chatHistory, toolContext, stats, modelOverride, cancellationToken))
            answer.Append(chunk);

        return (answer.ToString(), stats);
    }

    private async IAsyncEnumerable<string> StreamAgenticResponse(string connectionId, string chatId, string message, string messageContent, string? attachmentNote, List<object> chatHistory, ChatToolContext toolContext, ChatTurnStats stats, string? modelOverride, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Stopwatch turnStopwatch = Stopwatch.StartNew();
        bool inProject = toolContext.ProjectId != null;
        List<object> messages = [new { role = "system", content = BuildSystemPrompt(inProject, toolContext.IncludeLibrary) }];
        MistralFunction[] tools = ChatToolDefinitions.ForScope(inProject);

        List<MessageAttachment> allAttachments = await chatService.GetAttachmentsForChatAsync(Guid.Parse(chatId), activeOnly: true);
        if (allAttachments.Count > 0)
            messages.Add(new { role = "system", content = BuildAttachmentsListText(allAttachments) });

        messages.AddRange(chatHistory);
        messages.Add(new { role = "user", content = messageContent });

        if (attachmentNote != null)
            messages.Add(new { role = "system", content = attachmentNote });

        HashSet<string> executedToolCalls = [];
        int toolCallsLeft = MaxToolCallsPerTurn;
        int? firstRoundPromptTokens = null;
        int lastRoundPromptTokens = 0;
        bool finalRound = false;

        for (int i = 0; i <= MaxToolIterations; i++)
        {
            stats.Rounds++;
            Stopwatch roundStopwatch = Stopwatch.StartNew();
            await hubContext.Clients.Client(connectionId).ChatThinking();

            List<MistralToolCall>? toolCalls = null;
            bool anyContent = false;

            // The final round keeps the tools in the request but can't call them, so the turn always ends with an answer
            MistralChatRequest request = new()
            {
                Messages = messages,
                Functions = tools,
                ReasoningEffort = MistralReasoningEffort.High,
                ToolChoice = finalRound ? MistralToolChoice.None : MistralToolChoice.Auto
            };

            for (int attempt = 0; attempt < 2; attempt++)
            {
                await foreach (MistralStreamChunk chunk in mistralClient.StreamAsync(request, modelOverride, cancellationToken))
                {
                    if (chunk.Reasoning != null)
                        await hubContext.Clients.Client(connectionId).ChatReasoningChunk(chunk.Reasoning);

                    if (chunk.Content != null)
                    {
                        anyContent = true;
                        stats.FirstToken ??= turnStopwatch.Elapsed;
                        yield return chunk.Content;
                    }

                    if (i == 0 && chunk.PromptTokens is int promptTokens)
                        await chatService.UpdateLastContextTokensAsync(Guid.Parse(chatId), promptTokens);

                    // Every round re-sends the whole conversation, so this adds up to what Mistral bills for the turn
                    if (chunk.PromptTokens is int roundPromptTokens)
                    {
                        stats.PromptTokens += roundPromptTokens;
                        firstRoundPromptTokens ??= roundPromptTokens;
                        lastRoundPromptTokens = roundPromptTokens;
                    }

                    if (chunk.CompletionTokens is int roundCompletionTokens)
                        stats.CompletionTokens += roundCompletionTokens;

                    if (chunk.ToolCalls != null)
                        toolCalls = chunk.ToolCalls;
                }

                if (anyContent || toolCalls != null)
                    break;

                logger.Warning("Chat {ChatId} got an empty response on iteration {Iteration}, retrying once", chatId, i);
            }

            if (toolCalls == null || finalRound)
            {
                stats.FinalRound = roundStopwatch.Elapsed;
                yield break;
            }

            messages.Add(new
            {
                role = "assistant",
                tool_calls = toolCalls.Select(tc => new
                {
                    id = tc.Id,
                    type = "function",
                    function = new { name = tc.Name, arguments = tc.Arguments }
                }).ToArray()
            });

            // Select runs each lambda in order before the tasks are awaited, so counting down here is safe
            string[] results = await Task.WhenAll(toolCalls.Select(tc =>
            {
                if (!executedToolCalls.Add($"{tc.Name}:{NormalizeToolArguments(tc.Arguments)}"))
                {
                    logger.Information("Chat {ChatId} repeated identical {Tool} call, skipped", chatId, tc.Name);
                    return Task.FromResult($"You already called {tc.Name} with these exact arguments this turn — the result is above and would be identical. Don't repeat it: use a substantially different query, a different tool, or answer with what you have.");
                }

                // Only reached when one round asks for more calls than are left
                if (toolCallsLeft <= 0)
                    return Task.FromResult("Error: no tool calls left this turn. Answer with what you have.");

                toolCallsLeft--;
                return toolExecutor.ExecuteAsync(tc, message, toolContext, cancellationToken);
            }));

            stats.ToolCalls += toolCalls.Count;
            stats.ToolResults.AddRange(results);

            for (int j = 0; j < toolCalls.Count; j++)
                messages.Add(new { role = "tool", tool_call_id = toolCalls[j].Id, content = results[j] });

            // The last request's prompt doesn't hold this round's results yet, so add them as estimated tokens (~3 characters each)
            int grownTokens = lastRoundPromptTokens - (firstRoundPromptTokens ?? lastRoundPromptTokens) + results.Sum(r => r.Length) / 3;
            stats.LimitHit = 
                i + 1 == MaxToolIterations ? "rounds" :
                toolCallsLeft <= 0 ? "tool calls" :
                grownTokens > MaxTurnGrowthTokens ? "context" : null;

            if (stats.LimitHit != null)
            {
                finalRound = true;
                logger.Warning("Chat {ChatId} hit the {Limit} limit after {Rounds} rounds and {ToolCalls} tool calls, answering without tools",
                    chatId, stats.LimitHit, stats.Rounds, stats.ToolCalls);
                messages.Add(new { role = "system", content = "You can't use tools anymore this turn. Answer now with what you've found. If the question needs more than you could check, say briefly what is missing: the user can ask you to continue." });
            }
        }
    }

    private async Task CompactChatAsync(Chats chat) {
        Message[] uncompacted = await chatService.GetMessagesForContextAsync(chat.Id, chat.SummarizedThroughCreatedOn);
        if (uncompacted.Length <= MessagesKeptUncompacted) return;

        var toFold = uncompacted.Take(uncompacted.Length - MessagesKeptUncompacted).ToList();
        DateTime cutoff = toFold[^1].CreatedOn;
        string transcript = string.Join("\n\n", toFold.Select(m => $"{m.MessageRole}: {m.Content}"));

        string prompt = $"""
            Summarize this excerpt of a conversation between a user and a research-assistant chatbot, in a concise paragraph (aim for around 600 words).
            Focus on: what the user is trying to accomplish or find out, key facts or conclusions established, and any preferences or constraints the user stated.
            Discard any information that is not relevant to the current conversation.
            Do not include any [SRC:...] citation markers or [AI][/AI] tags — this summary is background context only, never a source to cite from.
            {(string.IsNullOrEmpty(chat.ContextSummary) ? "" : $"Existing summary of earlier parts of the conversation — preserve its important details, don't drop them:\n{chat.ContextSummary}\n\nIncorporate this with the new content below into one updated summary.")}

            Conversation excerpt:
            {transcript}
        """;

        MistralCompletion result = await mistralClient.CompleteAsync(new MistralChatRequest
        {
            Messages = [new { role = "user", content = prompt }],
            Temperature = 0f,
            ReasoningEffort = MistralReasoningEffort.None,
            MaxTokens = MaxSummaryTokens
        });

        string summary = StripAiTags(StripCitationMarkers(result.Content ?? ""));

        await chatService.UpdateCompactionAsync(chat.Id, summary, cutoff);
        chat.ContextSummary = summary;
        chat.SummarizedThroughCreatedOn = cutoff;

        logger.Information("Compacted chat {ChatId} through {Cutoff}, folded {Count} messages", chat.Id, cutoff, toFold.Count);
    }

    private async Task<(Chats Chat, List<object> History)?> LoadChatHistoryAsync(string chatId, string userId)
    {
        try
        {
            Chats? chat = await chatService.GetByIdAsync(Guid.Parse(chatId));

            if (chat == null || chat.UserId != Guid.Parse(userId))
            {
                logger.Warning("Chat with ID {ChatId} not found or user not authorized", chatId);
                return null;
            }

            if (chat.LastContextTokens is int t && t >= MaxHistoryTokens)
            {
                try { await CompactChatAsync(chat); }
                catch (Exception ex) { logger.Error(ex, "Compaction failed for chat {ChatId}", chatId); }
            }

            Message[] recentMessages = await chatService.GetMessagesForContextAsync(chat.Id, chat.SummarizedThroughCreatedOn);
            List<MessageAttachment> attachments = await chatService.GetAttachmentsForChatAsync(chat.Id, activeOnly: true);
            return (chat, BuildChatHistory(chat, recentMessages, attachments, chatId));
        }
        catch (Exception ex)
        {
            logger.Error(ex, "Failed to load messages for chat {ChatId}", chatId);
            return null;
        }
    }

    private List<object> BuildChatHistory(Chats chat, Message[] recentMessages, List<MessageAttachment> attachments, string chatId)
    {
        List<object> chatHistory = [];

        if (!string.IsNullOrEmpty(chat.ContextSummary))
            chatHistory.Add(new { role = "assistant", content = $"[Summary of earlier conversation]\n{chat.ContextSummary}" });

        Dictionary<Guid, string> attached = AttachmentsForHistory(recentMessages, attachments, MaxHistoryAttachmentTokens);

        foreach (var messageItem in recentMessages)
        {
            string? role = messageItem.MessageRole switch
            {
                var r when r == MessageRole.User.ToString() => "user",
                var r when r == MessageRole.Assistant.ToString() => "assistant",
                _ => null
            };

            if (role == null)
            {
                logger.Warning("Unknown message role {MessageRole} in chat {ChatId}", messageItem.MessageRole, chatId);
                continue;
            }

            // Files go back into the message they came with, at the same place every turn, so the prompt cache holds
            string content = attached.TryGetValue(messageItem.Id, out string? files) ? $"{messageItem.Content}\n\n{files}" : messageItem.Content;
            chatHistory.Add(new { role, content });
        }

        return chatHistory;
    }

    /// <summary>
    /// What goes with each earlier message for the files attached to it: the whole text of small files, newest first
    /// while the budget lasts, and a short reference for large files and for small ones past the budget, which the
    /// model can still read with read_attachment
    /// </summary>
    internal static Dictionary<Guid, string> AttachmentsForHistory(Message[] messages, IEnumerable<MessageAttachment> attachments, int budgetTokens)
    {
        ILookup<Guid, MessageAttachment> byMessage = attachments.Where(a => a.MessageId != null).ToLookup(a => a.MessageId!.Value);
        Dictionary<Guid, string> result = [];
        int left = budgetTokens;

        for (int i = messages.Length - 1; i >= 0; i--)
        {
            List<string> parts = [];
            foreach (MessageAttachment attachment in byMessage[messages[i].Id])
            {
                int tokens = (attachment.ExtractedText?.Length ?? 0) / 3;
                if (!attachment.IsChunked && !string.IsNullOrEmpty(attachment.ExtractedText) && tokens <= left)
                {
                    parts.Add(InlineAttachment(attachment));
                    left -= tokens;
                }
                else
                    parts.Add($"[Attached file: {attachment.FileName} (id: {attachment.Id}), not included here: read it with read_attachment or search it with search_attachment_content]");
            }

            if (parts.Count > 0)
                result[messages[i].Id] = string.Join("\n\n", parts);
        }

        return result;
    }

    /// <summary>
    /// An attachment's whole text as it goes into the conversation, with [p. N] markers when it has pages.
    /// </summary>
    internal static string InlineAttachment(MessageAttachment attachment)
        => $"[Attached file: {attachment.FileName} (id: {attachment.Id})]\n{DocumentReader.WithPageMarkers(attachment.ExtractedText ?? "", attachment.PageStarts)}";

    private async Task<Guid?> SaveUserMessageAsync(string message, string chatId, string userId)
    {
        try
        {
            Guid messageId = await chatService.CreateMessageAsync(new MessagesCreateDto
            {
                SenderId = Guid.Parse(userId),
                ChatId = Guid.Parse(chatId),
                MessageRole = MessageRole.User.ToString(),
                Content = message
            });
            logger.Information("User message saved for chat {ChatId}", chatId);
            return messageId;
        }
        catch (Exception ex)
        {
            logger.Error(ex, "Failed to save user message for chat {ChatId}", chatId);
            return null;
        }
    }

    internal static (string Content, string? AttachmentNote) BuildMessageWithAttachments(string message, List<MessageAttachment> attachments)
    {
        if (attachments.Count == 0) return (message, null);

        StringBuilder content = new(message);
        StringBuilder note = new();

        foreach (var attachment in attachments) 
        {
            if (!attachment.IsChunked)
            {
                content.AppendLine();
                content.AppendLine();
                content.AppendLine(InlineAttachment(attachment));
            }
            else
            {
                note.AppendLine($"The user just attached a large file, \"{attachment.FileName}\" (id: {attachment.Id}), too large to include whole. Use search_attachment_content to find the relevant sections, or read_attachment to read it: its first read gives an outline.");
            }
        }

        return (content.ToString(), note.Length > 0 ? note.ToString() : null);
    }

    internal static string BuildAttachmentsListText(List<MessageAttachment> attachments)
    {
        StringBuilder sb = new();
        sb.AppendLine("Files attached to this chat. Small ones are in the conversation with the message they came with; read or search large ones with read_attachment and search_attachment_content:");

        foreach (var attachment in attachments)
        {
            List<string> facts = [attachment.IsChunked ? "large document" : "small document"];
            if (AttachmentSize(attachment) is string size) facts.Add(size);

            // The document's own title says more than a file name like scan_0012.pdf. Older attachments still have a generated description.
            string about = AttachmentTitle(attachment) is string title 
                ? $" - \"{title}\""
                : string.IsNullOrEmpty(attachment.Description) ? "" : $" - {attachment.Description}";

            sb.AppendLine($"- {attachment.FileName} (id: {attachment.Id}) [{string.Join(", ", facts)}]{about} - Cite as: [ATTACH:{attachment.Id}]");
        }

        return sb.ToString();
    }

    private static string? AttachmentSize(MessageAttachment attachment)
        => attachment.PageStarts is { Length: > 0 } pages 
            ? (pages.Length == 1 ? "1 page" : $"{pages.Length} pages")
            : attachment.ExtractedText is { Length: > 0} text
                ? $"~{CountWords(text).ToString("N0", CultureInfo.InvariantCulture)} words"
                : null;

    private static string? AttachmentTitle(MessageAttachment attachment)
        => attachment.ExtractedText is { Length: > 0} text && IngestionService.FindHeadings(text) is [var first, ..] ? first.Heading : null;

    private static int CountWords(string text)
    {
        int words = 0;
        bool inWord = false;

        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c)) inWord = false;
            else if (!inWord) { inWord = true; words++; }
        }

        return words;
    }

    private async Task<bool> SaveResponseAsync(string response, string chatId, string userId)
    {
        if (string.IsNullOrEmpty(response)) return false;

        try
        {
            await chatService.CreateMessageAsync(new MessagesCreateDto
            {
                SenderId = Guid.Parse(userId),
                ChatId = Guid.Parse(chatId),
                MessageRole = MessageRole.Assistant.ToString(),
                Content = response
            });
            logger.Information("AI response saved for chat {ChatId}", chatId);
            return true;
        }
        catch (Exception ex)
        {
            logger.Error(ex, "Failed to save AI response for chat {ChatId}", chatId);
            return false;
        }
    }

    // Re-serializing drops whitespace differences, lowercasing catches "Compaction" vs "compaction
    private static string NormalizeToolArguments(string arguments)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(arguments);
            return JsonSerializer.Serialize(doc.RootElement).ToLowerInvariant();
        }
        catch (JsonException)
        {
            return arguments.Trim().ToLowerInvariant();
        }
    }
}
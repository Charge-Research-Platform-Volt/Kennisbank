using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WireMock.Matchers;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace KnowledgeBank.IntegrationTests.Infrastructure;

/// <summary>
/// Local stand-in for the OpenAI-compatible embeddings API and the Mistral API, so tests never
/// reach a real (paid) service. Embeddings are deterministic: the same text always gets the same vector.
/// Mistral has no routes on purpose; any call to it fails with a 404, except scripted chats (see ScriptChat).
/// Also answers the one Headscale lookup that deleting a user makes, and stands in for Gotenberg's
/// Word-to-PDF conversion.
/// </summary>
public sealed class FakeAiServer : IDisposable
{
    public const int Dimensions = 1024;

    /// <summary>What every "conversion" returns, whatever was sent.</summary>
    public static readonly byte[] ConvertedPdf = "%PDF-1.4 converted by fake gotenberg"u8.ToArray();

    /// <summary>
    /// Makes conversions fail with a 503 while set. Global rather than targeted, because the multipart body is a
    /// compressed docx with nothing to match on; tests in the collection run one at a time, so set it in a try/finally.
    /// </summary>
    public volatile bool FailConversions;

    /// <summary>
    /// The pages fake Mistral OCR returns for any document while set; null leaves OCR unanswered (404), as tests not
    /// about OCR expect. Global like <see cref="FailConversions"/>, because the OCR request only carries a file URL, so
    /// set it in a try/finally.
    /// </summary>
    public volatile string[]? OcrPages;

    private readonly WireMockServer server = WireMockServer.Start();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> failMarkers = new();

    public string EmbeddingsEndpoint => $"{server.Url}/embeddings/v1";
    public string MistralEndpoint => $"{server.Url}/mistral";
    public string Url => server.Url!;

    /// <summary>Number of embedding requests received so far.</summary>
    public int EmbeddingRequests { get; private set; }

    public FakeAiServer()
    {
        server
            .Given(Request.Create().WithPath("/embeddings/v1/embeddings").UsingPost())
            .RespondWith(Response.Create().WithCallback(request =>
            {
                EmbeddingRequests++;

                JsonNode body = JsonNode.Parse(request.Body!)!;
                string[] inputs = body["input"] is JsonArray array
                    ? [.. array.Select(n => n!.GetValue<string>())]
                    : [body["input"]!.GetValue<string>()];

                // A 500 isn't retried by EmbeddingService, so a failure test doesn't wait on backoff
                if (failMarkers.Keys.Any(marker => inputs.Any(input => input.Contains(marker))))
                    return new WireMock.ResponseMessage { StatusCode = 500, BodyData = Body("""{"error":{"message":"fake failure"}}""") };
                bool base64 = body["encoding_format"]?.GetValue<string>() == "base64";

                var data = inputs.Select((text, i) => new
                {
                    @object = "embedding",
                    index = i,
                    embedding = base64 ? (object)Convert.ToBase64String(ToBytes(VectorFor(text))) : VectorFor(text)
                });

                string json = JsonSerializer.Serialize(new
                {
                    @object = "list",
                    data,
                    model = body["model"]?.GetValue<string>() ?? "fake",
                    usage = new { prompt_tokens = inputs.Sum(t => t.Length / 4), total_tokens = inputs.Sum(t => t.Length / 4) }
                });

                return new WireMock.ResponseMessage
                {
                    StatusCode = 200,
                    Headers = new Dictionary<string, WireMock.Types.WireMockList<string>> { ["Content-Type"] = new("application/json") },
                    BodyData = Body(json)
                };
            }));

        // Mistral OCR: upload the file, get a signed URL for it, run OCR on that URL, delete the file
        server
            .Given(Request.Create().WithPath("/mistral/files").UsingPost())
            .RespondWith(Response.Create().WithCallback(_ => OcrPages == null
                ? new WireMock.ResponseMessage { StatusCode = 404, BodyData = Body("No matching mapping found") }
                : JsonResponse("""{"id":"fake-ocr-file"}""")));
        server
            .Given(Request.Create().WithPath("/mistral/files/fake-ocr-file/url").UsingGet())
            .RespondWith(Response.Create().WithCallback(_ => JsonResponse("""{"url":"https://files.invalid/fake-ocr-file"}""")));
        server
            .Given(Request.Create().WithPath("/mistral/ocr").UsingPost())
            .RespondWith(Response.Create().WithCallback(_ => OcrPages is string[] pages
                ? JsonResponse(JsonSerializer.Serialize(new { model = "fake-ocr", pages = pages.Select((markdown, index) => new { index, markdown }) }))
                : new WireMock.ResponseMessage { StatusCode = 404, BodyData = Body("No matching mapping found") }));
        server
            .Given(Request.Create().WithPath("/mistral/files/fake-ocr-file").UsingDelete())
            .RespondWith(Response.Create().WithStatusCode(200));

        // Headscale: test users never have a VPN account, so deleting a user finds nothing to remove
        server
            .Given(Request.Create().WithPath("/headscale/api/v1/user").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody("""{"users":[]}"""));

        server
            .Given(Request.Create().WithPath("/gotenberg/forms/libreoffice/convert").UsingPost())
            .RespondWith(Response.Create().WithCallback(_ => FailConversions
                ? new WireMock.ResponseMessage { StatusCode = 503, BodyData = Body("LibreOffice is unavailable") }
                : new WireMock.ResponseMessage
                {
                    StatusCode = 200,
                    Headers = new Dictionary<string, WireMock.Types.WireMockList<string>> { ["Content-Type"] = new("application/pdf") },
                    BodyData = new WireMock.Util.BodyData { BodyAsBytes = ConvertedPdf, DetectedBodyType = WireMock.Types.BodyType.Bytes }
                }));
    }

    /// <summary>
    /// Makes embedding requests fail with a 500 while any of their texts contains <paramref name="marker"/>.
    /// Targeted on purpose: background ingestion from other tests keeps working normally.
    /// </summary>
    public void FailEmbeddingsContaining(string marker) => failMarkers[marker] = 0;

    public void StopFailing(string marker) => failMarkers.TryRemove(marker, out _);

    /// <summary>
    /// Scripted Mistral chat for tests of the chat's tool loop. Only chat requests whose body contains
    /// <paramref name="marker"/> are answered, so every other Mistral call still gets a 404. While tools may be called,
    /// each request gets <paramref name="toolCallsPerRound"/> get_item_details calls whose arguments differ every time,
    /// so the duplicate guard doesn't skip them. A request with tool_choice "none" gets <see cref="ScriptedChat.FinalAnswer"/>.
    /// The reported prompt tokens grow by <paramref name="promptTokensGrowthPerRound"/> each round.
    /// </summary>
    public ScriptedChat ScriptChat(string marker, int toolCallsPerRound = 1, int promptTokensGrowthPerRound = 0)
    {
        ScriptedChat chat = new();

        server
            .Given(Request.Create().WithPath("/mistral/chat/completions").UsingPost().WithBody(new WildcardMatcher($"*{marker}*")))
            .RespondWith(Response.Create().WithCallback(request =>
            {
                int round;
                lock (chat.Requests)
                {
                    chat.Requests.Add(request.Body!);
                    round = chat.Requests.Count - 1;
                }

                bool toolsAllowed = !request.Body!.Contains("\"tool_choice\":\"none\"");
                object delta = toolsAllowed
                    ? new
                    {
                        tool_calls = Enumerable.Range(0, toolCallsPerRound).Select(i => new
                        {
                            index = i,
                            id = $"call-{round}-{i}",
                            function = new { name = "get_item_details", arguments = $$"""{"id":"not-a-guid-{{round}}-{{i}}"}""" }
                        })
                    }
                    : new { content = ScriptedChat.FinalAnswer };

                string chunk = JsonSerializer.Serialize(new
                {
                    choices = new[] { new { delta, finish_reason = toolsAllowed ? "tool_calls" : "stop" } },
                    // total_tokens stays tiny: the rate limiter counts it, and the tests allow only 1000 tokens a minute
                    usage = new { prompt_tokens = 1000 + round * promptTokensGrowthPerRound, completion_tokens = 1, total_tokens = 1 }
                });

                return new WireMock.ResponseMessage
                {
                    StatusCode = 200,
                    Headers = new Dictionary<string, WireMock.Types.WireMockList<string>> { ["Content-Type"] = new("text/event-stream") },
                    BodyData = Body($"data: {chunk}\n\ndata: [DONE]\n\n")
                };
            }));

        return chat;
    }

    /// <summary>Deterministic unit vector derived from the text.</summary>
    public static float[] VectorFor(string text)
    {
        float[] vector = new float[Dimensions];
        byte[] seed = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        Random random = new(BitConverter.ToInt32(seed, 0));

        double norm = 0;
        for (int i = 0; i < Dimensions; i++)
        {
            vector[i] = (float)(random.NextDouble() * 2 - 1);
            norm += vector[i] * vector[i];
        }

        float scale = (float)(1 / Math.Sqrt(norm));
        for (int i = 0; i < Dimensions; i++) vector[i] *= scale;
        return vector;
    }

    private static byte[] ToBytes(float[] vector)
    {
        byte[] bytes = new byte[vector.Length * sizeof(float)];
        Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
        return bytes;
    }
    private static WireMock.ResponseMessage JsonResponse(string json) => new()
    {
        StatusCode = 200,
        Headers = new Dictionary<string, WireMock.Types.WireMockList<string>> { ["Content-Type"] = new("application/json") },
        BodyData = Body(json)
    };


    private static WireMock.Util.BodyData Body(string json) => new()
    {
        BodyAsString = json,
        DetectedBodyType = WireMock.Types.BodyType.String,
        Encoding = Encoding.UTF8
    };

    public void Dispose() => server.Stop();
}

/// <summary>The request bodies a scripted chat received, in order</summary>
public sealed class ScriptedChat
{
    public const string FinalAnswer = "Final answer from the scripted chat";

    public List<string> Requests { get; } = [];
}

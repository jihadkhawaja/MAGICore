using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace MagiCore.Tests;

public sealed class QdrantMemoryStoreTests
{
    [Fact]
    public async Task ImageSearch_QdrantMetadataUpdatePreservesStoredVectorAcrossServices()
    {
        var handler = new PointHandler();
        using var client = new HttpClient(handler);
        var store = new QdrantMemoryStore(client, new QdrantMemoryStoreOptions
        {
            Endpoint = new Uri("https://qdrant.invalid/"),
            EmbeddingDimensions = 64
        });
        var writer = new MemoryService(store, imageEmbeddings: new LocalImageEmbeddingGenerator(64));
        var added = await writer.AddAsync(new byte[] { 10, 20, 30, 40, 50 }, "image/png",
            new MemoryAddOptions { Infer = false, Prompt = "Lunch receipt" });
        var original = handler.Point!["vector"]!.AsArray();

        var editor = new MemoryService(store, new LocalEmbeddingGenerator(64));
        await editor.UpdateAsync(Assert.Single(added.Memories).Id, new MemoryUpdate
        {
            Metadata = new Dictionary<string, string> { ["category"] = "expenses" }
        });

        Assert.True(JsonNode.DeepEquals(original, handler.Point!["vector"]));
        Assert.Equal("expenses", handler.Point["payload"]!["memory"]!["metadata"]!["category"]!.GetValue<string>());
    }

    private sealed class PointHandler : HttpMessageHandler
    {
        public JsonNode? Point { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Put)
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonNode>(cancellationToken);
                Point = body!["points"]![0];
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Contains("with_vector=true", request.RequestUri!.Query);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { result = Point }) };
        }
    }
}

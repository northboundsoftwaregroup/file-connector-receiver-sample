using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FileConnector.ReceiverSample;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FileConnector.ReceiverSample.Tests;

public sealed class ReceiverFactory : WebApplicationFactory<Program>
{
    public const string TokenA = "test-token-account-a";
    public const string TokenB = "test-token-account-b";
    public string StoreDirectory { get; } = Path.Combine(Path.GetTempPath(), $"fc-sample-{Guid.NewGuid():N}");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Receiver:StoreDirectory", StoreDirectory);
        builder.UseSetting("Receiver:Accounts:0:AccountId", "account-a");
        builder.UseSetting("Receiver:Accounts:0:TokenSha256", Hash(TokenA));
        builder.UseSetting("Receiver:Accounts:1:AccountId", "account-b");
        builder.UseSetting("Receiver:Accounts:1:TokenSha256", Hash(TokenB));
    }

    public static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

public sealed class DeliveryTests : IClassFixture<ReceiverFactory>
{
    // The exact example from the File Connector receiver documentation.
    private static readonly byte[] Example = Encoding.ASCII.GetBytes("sku,qty\nA1,2\n");
    private const string ExampleSha = "fa5959e17d78f3173ad130e50fe87904375c519b4a506c1d3057d67d21b9ae16";

    private readonly ReceiverFactory _factory;
    private readonly HttpClient _client;

    public DeliveryTests(ReceiverFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private static HttpRequestMessage Delivery(byte[] body, string id, string? sha = null, string name = "report-0001.csv",
        string token = ReceiverFactory.TokenA, string mediaType = "application/octet-stream")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/connector/deliver") { Content = new ByteArrayContent(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.TryAddWithoutValidation("X-Delivery-Id", id);
        request.Headers.TryAddWithoutValidation("X-Content-SHA256", sha ?? Convert.ToHexStringLower(SHA256.HashData(body)));
        request.Headers.TryAddWithoutValidation("X-File-Name", name);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        return request;
    }

    private static string NewId() => Guid.NewGuid().ToString("D");

    [Fact]
    public async Task Documented_example_returns_the_exact_receipt()
    {
        var id = NewId();
        var response = await _client.SendAsync(Delivery(Example, id, ExampleSha));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Length <= DeliveryRules.MaxReceiptBytes);

        using var receipt = JsonDocument.Parse(bytes);
        var root = receipt.RootElement;
        Assert.Equal(id, root.GetProperty("deliveryId").GetString());
        Assert.Equal(ExampleSha, root.GetProperty("sha256").GetString());
        Assert.Equal(13, root.GetProperty("length").GetInt64());
        Assert.Equal("report-0001.csv", root.GetProperty("sourceName").GetString());
        Assert.False(root.GetProperty("deduplicated").GetBoolean());
    }

    [Fact]
    public async Task Retry_with_same_id_returns_retained_receipt_and_stores_once()
    {
        var store = _factory.Services.GetRequiredService<IngestStore>();
        var before = store.Counts("account-a");
        var id = NewId();

        var first = await _client.SendAsync(Delivery(Example, id));
        var retry = await _client.SendAsync(Delivery(Example, id)); // e.g. the first response was lost

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        using var receipt = JsonDocument.Parse(await retry.Content.ReadAsStringAsync());
        Assert.Equal(id, receipt.RootElement.GetProperty("deliveryId").GetString());
        Assert.True(receipt.RootElement.GetProperty("deduplicated").GetBoolean());

        var after = store.Counts("account-a");
        Assert.Equal(before.Deliveries + 1, after.Deliveries);   // one stored object
        Assert.Equal(before.PendingJobs + 1, after.PendingJobs); // one downstream job
    }

    [Fact]
    public async Task Concurrent_retries_store_once()
    {
        var store = _factory.Services.GetRequiredService<IngestStore>();
        var before = store.Counts("account-a");
        var id = NewId();

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => _client.SendAsync(Delivery(Example, id))));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(before.Deliveries + 1, store.Counts("account-a").Deliveries);
    }

    [Fact]
    public async Task Reused_id_with_different_bytes_is_a_conflict()
    {
        var id = NewId();
        await _client.SendAsync(Delivery(Example, id));
        var other = Encoding.ASCII.GetBytes("sku,qty\nA1,3\n");

        var response = await _client.SendAsync(Delivery(other, id));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Reused_id_with_different_name_is_a_conflict()
    {
        var id = NewId();
        await _client.SendAsync(Delivery(Example, id, name: "report-0001.csv"));

        var response = await _client.SendAsync(Delivery(Example, id, name: "report-0002.csv"));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Same_id_from_another_account_is_a_separate_delivery()
    {
        var id = NewId();
        var a = await _client.SendAsync(Delivery(Example, id, token: ReceiverFactory.TokenA));
        var b = await _client.SendAsync(Delivery(Encoding.ASCII.GetBytes("other\n"), id, token: ReceiverFactory.TokenB));

        Assert.Equal(HttpStatusCode.OK, a.StatusCode);
        Assert.Equal(HttpStatusCode.OK, b.StatusCode);
    }

    [Fact]
    public async Task Empty_file_is_accepted()
    {
        var response = await _client.SendAsync(Delivery([], NewId(), name: "empty-0005.dat"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("cmm-measurements-0002.csv")]
    [InlineData("pos-daily-sales-0003.csv")]
    [InlineData("invoice-0004.xml")]
    public async Task Representative_test_files_are_accepted_with_manifest_hashes(string file)
    {
        var dataDir = Path.Combine(AppContext.BaseDirectory, "test-data");
        var bytes = await File.ReadAllBytesAsync(Path.Combine(dataDir, file));
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(dataDir, "manifest.json")));
        var entry = manifest.RootElement.GetProperty("files").EnumerateArray().Single(e => e.GetProperty("file").GetString() == file);

        var response = await _client.SendAsync(Delivery(bytes, NewId(), entry.GetProperty("sha256").GetString(), file));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var receipt = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(entry.GetProperty("length").GetInt64(), receipt.RootElement.GetProperty("length").GetInt64());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong-token")]
    public async Task Bad_or_missing_token_is_401(string? token)
    {
        var request = Delivery(Example, NewId(), token: token ?? "x");
        if (token is null) request.Headers.Authorization = null;

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Declared_hash_that_does_not_match_the_bytes_is_rejected()
    {
        var wrong = new string('0', 64);
        var response = await _client.SendAsync(Delivery(Example, NewId(), wrong));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("C1389D86-5FB2-4B0A-B317-383B22103364")]   // uppercase
    [InlineData("{c1389d86-5fb2-4b0a-b317-383b22103364}")] // braces
    [InlineData("c1389d865fb24b0ab317383b22103364")]       // no hyphens
    [InlineData("not-a-uuid")]
    public async Task Non_canonical_delivery_id_is_rejected(string id)
    {
        var response = await _client.SendAsync(Delivery(Example, id));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("CON.csv")]
    [InlineData("lpt1")]
    [InlineData("report.csv.ready")]
    [InlineData("report.")]
    [InlineData("../report.csv")]
    [InlineData("my report.csv")]
    [InlineData(".hidden")]
    public async Task Unsupported_file_name_is_rejected(string name)
    {
        var response = await _client.SendAsync(Delivery(Example, NewId(), name: name));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Duplicate_identity_header_is_rejected()
    {
        var request = Delivery(Example, NewId());
        request.Headers.TryAddWithoutValidation("X-Delivery-Id", NewId());

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Wrong_media_type_is_415()
    {
        var response = await _client.SendAsync(Delivery(Example, NewId(), mediaType: "text/csv"));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task Payload_over_10_MiB_is_413()
    {
        var big = new byte[DeliveryRules.MaxBytes + 1];
        var response = await _client.SendAsync(Delivery(big, NewId(), name: "big.bin"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task Payload_of_exactly_10_MiB_is_accepted()
    {
        var max = new byte[DeliveryRules.MaxBytes];
        var response = await _client.SendAsync(Delivery(max, NewId(), name: "max.bin"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}

public sealed class StatsRouteTests : IClassFixture<ReceiverFactory>
{
    private readonly HttpClient _client;
    public StatsRouteTests(ReceiverFactory factory) => _client = factory.CreateClient();

    [Fact]
    public async Task Stats_route_is_off_by_default()
    {
        var response = await _client.GetAsync("/stats");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}

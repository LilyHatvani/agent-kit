using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentKit.Embeddings.Tests;

/// <summary>
/// An embedding provider on this machine's loopback, speaking the OpenAI-compatible shape the client calls
/// (<c>POST /v1/embeddings</c>, <c>{ model, input: [...] }</c> → <c>{ data: [{ index, embedding }] }</c>): a real HTTP
/// server the test starts, never the network. Its vectors are designed, not learned, so a test knows which texts are near:
/// the first 16 numbers count words of a few fixed concepts (sign-in, pictures, formats, deploys, pottery, …), so texts that
/// share a concept and no word are near in meaning; every other word adds a little to one of 47 numbers picked by a stable
/// hash of it, so two texts that share no concept are far apart unless they share words. Another model name (not
/// <see cref="Model"/>) turns the vector around, so a vector of one model never matches a query of another.
/// <para>It can be made to fail as providers do (<see cref="Mode"/>): down (503), slow (answers after
/// <see cref="SlowFor"/>), rate-limited (429, with a Retry-After when asked), refusing the key (401), refusing the request
/// (400), redirecting (307), answering in a wrong shape. It records every request's bearer token, model and inputs.</para>
/// </summary>
public sealed class FakeEmbeddingProvider : IAsyncDisposable
{
    public const string Model = "fake-embed-v1";
    public const int Dimensions = 64;

    public enum Behaviour { Normal, Down, Slow, RateLimited, Unauthorized, BadRequest, Redirect, Malformed }

    public Behaviour Mode { get; set; } = Behaviour.Normal;
    public TimeSpan SlowFor { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>With <see cref="Behaviour.RateLimited"/>: the Retry-After it sends, in seconds, or none.</summary>
    public int? RetryAfterSeconds { get; set; }

    /// <summary>How many requests reached the address a redirect points to (it must stay 0: the key is never followed there).</summary>
    public int RedirectTargetHits => Volatile.Read(ref _redirectTargetHits);

    private int _redirectTargetHits;

    /// <summary>Every request, as the bearer token it carried, the model it named and the texts it asked for.</summary>
    public ConcurrentQueue<(string? Authorization, string? Model, string[] Inputs)> Requests { get; } = new();

    public int RequestCount => Requests.Count;

    public string BaseUrl { get; private set; } = "";

    /// <summary>When set, answers every request instead of <see cref="Mode"/> (after the request is recorded).</summary>
    public Func<HttpContext, string[], Task>? Custom { get; set; }

    /// <summary>Every request's headers, as they arrived (name → value).</summary>
    public ConcurrentQueue<Dictionary<string, string>> Headers { get; } = new();

    /// <summary>Another server, on 127.0.0.2: where a hostile redirect points. It counts every request it gets.</summary>
    public string OtherHost { get; private set; } = "";

    /// <summary>How many requests reached <see cref="OtherHost"/>.</summary>
    public int OtherHostHits => Volatile.Read(ref _otherHostHits);

    private int _otherHostHits;
    private WebApplication? _app;
    private WebApplication? _other;

    private static readonly double[] OneNumber = [1.0];

    private static readonly string[][] Concepts =
    [
        ["login", "passkey", "passkeys", "password", "passwords", "credential", "credentials", "authentication", "authenticate", "signin"],
        ["thumbnail", "thumbnails", "image", "images", "picture", "pictures", "photo", "photos", "gallery", "preview", "previews"],
        ["webp", "avif", "png", "jpeg", "format", "formats"],
        ["deploy", "deploys", "release", "releases", "railway", "production"],
        ["kiln", "glaze", "firing", "pottery", "cone", "clay"],
        ["push", "notification", "notifications", "alert", "alerts", "notify"],
        ["payment", "payments", "billing", "invoice", "invoices", "subscription"],
        ["bucket", "upload", "uploads", "storage"],
        ["export", "backup", "backups", "download"],
        ["czech", "english", "translation", "translate", "locale"],
    ];

    public static async Task<FakeEmbeddingProvider> StartAsync()
    {
        var fake = new FakeEmbeddingProvider();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.MapPost("/v1/embeddings", (Delegate)fake.HandleAsync);
        app.MapPost("/elsewhere/embeddings", () => { Interlocked.Increment(ref fake._redirectTargetHits); return Results.StatusCode(500); });
        await app.StartAsync();
        fake._app = app;
        fake.BaseUrl = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single() + "/v1";

        var other = WebApplication.CreateSlimBuilder();
        other.WebHost.UseUrls("http://127.0.0.2:0");
        other.Logging.ClearProviders();
        var otherApp = other.Build();
        otherApp.Run(ctx => { Interlocked.Increment(ref fake._otherHostHits); ctx.Response.StatusCode = 500; return Task.CompletedTask; });
        await otherApp.StartAsync();
        fake._other = otherApp;
        fake.OtherHost = otherApp.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return fake;
    }

    private async Task<IResult> HandleAsync(HttpContext ctx)
    {
        var body = JsonNode.Parse(await new StreamReader(ctx.Request.Body).ReadToEndAsync())!;
        var model = body["model"]?.GetValue<string>();
        var inputs = body["input"]!.AsArray().Select(i => i!.GetValue<string>()).ToArray();
        Requests.Enqueue((ctx.Request.Headers.Authorization.ToString(), model, inputs));
        Headers.Enqueue(ctx.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase));
        if (Custom is { } custom)
        {
            await custom(ctx, inputs);
            return Results.Empty;
        }
        switch (Mode)
        {
            case Behaviour.Down: return Results.StatusCode(503);
            case Behaviour.RateLimited:
                if (RetryAfterSeconds is { } after) ctx.Response.Headers.RetryAfter = after.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.StatusCode(429);
            case Behaviour.BadRequest: return Results.Json(new { error = new { message = "Model not exist: echo of the input" } }, statusCode: 400);
            case Behaviour.Redirect: return Results.Redirect("/elsewhere/embeddings", permanent: false, preserveMethod: true);
            case Behaviour.Malformed:
                return Results.Json(new { data = new[] { new { index = 0, embedding = OneNumber } } }); // one vector, whatever was asked
            case Behaviour.Unauthorized: return Results.Json(new { error = new { message = "Incorrect API key provided" } }, statusCode: 401);
            case Behaviour.Slow:
                try { await Task.Delay(SlowFor, ctx.RequestAborted); }
                catch (OperationCanceledException) { return Results.StatusCode(499); }
                break;
        }
        var data = new JsonArray(inputs.Select((text, i) => (JsonNode)new JsonObject
        {
            ["object"] = "embedding", ["index"] = i, ["embedding"] = new JsonArray(VectorOf(text, model).Select(x => (JsonNode)x).ToArray()),
        }).ToArray());
        return Results.Json(new JsonObject { ["object"] = "list", ["data"] = data, ["model"] = model });
    }

    /// <summary>The designed answer for <paramref name="inputs"/>, as JSON text: index i for input i, in the order <paramref name="order"/> gives (default: input order).</summary>
    public static string AnswerFor(string[] inputs, IEnumerable<int>? order = null) =>
        new JsonObject
        {
            ["object"] = "list",
            ["data"] = new JsonArray((order ?? Enumerable.Range(0, inputs.Length)).Select(i => (JsonNode)new JsonObject
            {
                ["index"] = i, ["embedding"] = new JsonArray(VectorOf(inputs[i]).Select(x => (JsonNode)x).ToArray()),
            }).ToArray()),
        }.ToJsonString();

    /// <summary>Writes <paramref name="json"/> with <paramref name="status"/>.</summary>
    public static Task Write(HttpContext ctx, string json, int status = 200)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        return ctx.Response.WriteAsync(json);
    }

    /// <summary>Starts a body and then sends a space every 50 ms until the client goes away.</summary>
    public static async Task Drip(HttpContext ctx, string start = "{")
    {
        await ctx.Response.WriteAsync(start, ctx.RequestAborted);
        try
        {
            while (!ctx.RequestAborted.IsCancellationRequested)
            {
                await ctx.Response.WriteAsync(" ", ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                await Task.Delay(50, ctx.RequestAborted);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    /// <summary>The designed vector of a text (not normalised: the client normalises what it receives).</summary>
    public static double[] VectorOf(string text, string? model = Model)
    {
        var v = new double[Dimensions];
        foreach (var word in System.Text.RegularExpressions.Regex.Matches(text.ToLowerInvariant(), @"\p{L}+").Select(m => m.Value))
        {
            var concept = Array.FindIndex(Concepts, c => c.Contains(word));
            if (concept >= 0) v[concept] += 1;
            else v[16 + (int)(Fnv(word) % 47)] += 0.25;
        }
        v[Dimensions - 1] += 0.01; // never all zero
        if (model != Model) Array.Reverse(v);
        return v;
    }

    private static uint Fnv(string s)
    {
        var h = 2166136261u;
        foreach (var c in s) h = (h ^ c) * 16777619u;
        return h;
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
        if (_other is not null) await _other.DisposeAsync();
    }
}

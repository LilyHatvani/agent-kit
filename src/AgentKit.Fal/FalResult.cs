using System.Text.Json.Nodes;

namespace AgentKit.Fal;

/// <summary>
/// A request's result, fal's answer whole: its shape is the endpoint's (an image model answers <c>images</c>, a
/// background remover <c>image</c>, an audio model something else). The readers below cover the picture models; anything
/// else reads <see cref="Raw"/>.
/// </summary>
/// <param name="Raw">fal's answer as it came.</param>
public sealed record FalResult(JsonObject Raw)
{
    /// <summary>
    /// Each output picture's address, in output order: every <c>images[n].url</c> that is a non-empty string; when there is
    /// no <c>images</c> array, the one <c>image.url</c>. Empty when the answer names no picture: for a picture model that
    /// is an answer to ask for again, not a result.
    /// </summary>
    public IReadOnlyList<string> ImageUrls()
    {
        if (Raw["images"] is JsonArray images)
        {
            var urls = new List<string>();
            foreach (var image in images)
                if (image is JsonObject o && UrlOf(o) is { } url) urls.Add(url);
            return urls;
        }
        return Raw["image"] is JsonObject one && UrlOf(one) is { } single ? [single] : [];
    }

    /// <summary>Whether the provider's own safety checker flagged an output: any <c>true</c> in <c>has_nsfw_concepts</c>.</summary>
    public bool FlaggedNsfw() =>
        Raw["has_nsfw_concepts"] is JsonArray flags && flags.Any(f => f is JsonValue v && v.TryGetValue<bool>(out var b) && b);

    private static string? UrlOf(JsonObject image) =>
        image["url"] is JsonValue v && v.TryGetValue<string>(out var url) && url.Length > 0 ? url : null;
}

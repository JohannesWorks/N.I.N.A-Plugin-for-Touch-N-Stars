using System.Text.Json.Serialization;

namespace TouchNStars.Server.V3.Core;

/// <summary>An error of the contract: <paramref name="Code"/> is stable, <paramref name="Message"/> is for logs.</summary>
internal sealed record ErrorInfo(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message);

/// <summary>The content of a topic whose device could not be read.</summary>
internal sealed record TopicError([property: JsonPropertyName("error")] ErrorInfo Error)
{
    public static TopicError ReadFailed(string topic, string message) => new(new ErrorInfo($"{topic}.readFailed", message));
}

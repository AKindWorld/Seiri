using System.Text.Json;
using System.Text.Json.Serialization;
using Seiri.Core.Models;

namespace Seiri.Core.Tagging;

/// <summary>
/// Newline-delimited JSON over the worker stdin/stdout pipe.
/// Worker never writes sidecar .txt and never opens seiri.db.
/// </summary>
public static class TaggerProtocol
{
    public const string Hello = "hello";
    public const string Tag = "tag";
    public const string Cancel = "cancel";
    public const string Bye = "bye";
    public const string Ready = "ready";
    public const string Decoded = "decoded";
    public const string Ok = "ok";
    public const string Fail = "fail";
    public const string Fatal = "fatal";

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string Write(object message) => JsonSerializer.Serialize(message, Json);

    public static bool TryRead(string? line, out string op, out string json)
    {
        op = "";
        json = "";
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        var trimmed = line.Trim();
        if (trimmed[0] != '{')
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (!doc.RootElement.TryGetProperty("op", out var opEl))
            {
                return false;
            }

            var value = opEl.GetString();
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            op = value;
            json = trimmed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static T Deserialize<T>(string json) =>
        JsonSerializer.Deserialize<T>(json, Json) ?? throw new JsonException($"Could not read {typeof(T).Name}.");
}

public sealed class TaggerHello
{
    public string Op { get; set; } = TaggerProtocol.Hello;
    public string AppHome { get; set; } = "";
    public string Provider { get; set; } = "Auto";
    public int MaxTags { get; set; } = 128;
    public List<TaggerHelloModel> Models { get; set; } = [];
}

public sealed class TaggerHelloModel
{
    public string Id { get; set; } = "";
    public string Preprocess { get; set; } = "WdV3";
    public float General { get; set; } = 0.35f;
    public float Character { get; set; } = 0.85f;
}

public sealed class TaggerTag
{
    public string Op { get; set; } = TaggerProtocol.Tag;
    public string Id { get; set; } = "";
    public string Path { get; set; } = "";
}

public sealed class TaggerCancel
{
    public string Op { get; set; } = TaggerProtocol.Cancel;
}

public sealed class TaggerBye
{
    public string Op { get; set; } = TaggerProtocol.Bye;
}

public sealed class TaggerReady
{
    public string Op { get; set; } = TaggerProtocol.Ready;
    public int Pid { get; set; }
    public List<TaggerReadyModel> Models { get; set; } = [];
}

public sealed class TaggerReadyModel
{
    public string Id { get; set; } = "";
    public string Provider { get; set; } = "CPU";
}

public sealed class TaggerDecoded
{
    public string Op { get; set; } = TaggerProtocol.Decoded;
    public string Id { get; set; } = "";
    public string FileName { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
}

public sealed class TaggerOk
{
    public string Op { get; set; } = TaggerProtocol.Ok;
    public string Id { get; set; } = "";
    public string FileName { get; set; } = "";
    public RatingScore? Rating { get; set; }
    public List<ScoredTag> Tags { get; set; } = [];
}

public sealed class TaggerFail
{
    public string Op { get; set; } = TaggerProtocol.Fail;
    public string Id { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Message { get; set; } = "";
    public bool Retryable { get; set; }
}

public sealed class TaggerFatal
{
    public string Op { get; set; } = TaggerProtocol.Fatal;
    public string Message { get; set; } = "";
}

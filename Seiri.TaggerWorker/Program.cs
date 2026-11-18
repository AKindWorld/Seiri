using System.Text;
using Seiri.Core;
using Seiri.Core.Models;
using Seiri.Core.Tagging;
using Seiri.Onnx;

namespace Seiri.TaggerWorker;

/// <summary>
/// Protocol: newline-delimited JSON on stdin/stdout (see <see cref="TaggerProtocol"/>).
/// This process decodes and runs ONNX taggers. It never writes sidecar .txt
/// and never opens seiri.db — the parent persists.
/// </summary>
internal static class Program
{
    private static readonly object SendLock = new();
    private static StreamWriter? _out;
    private static string _modelsDirectory = "";
    private static string _provider = "Auto";
    private static int _maxTags = 128;
    private static readonly List<(OnnxTagger Tagger, TaggerHelloModel Options)> Taggers = [];

    private static async Task<int> Main(string[] args)
    {
        var home = ReadArg(args, "--home") ?? AppContext.BaseDirectory;
        _provider = ReadArg(args, "--provider") ?? "Auto";
        try
        {
            var logs = Path.Combine(home, "logs");
            Directory.CreateDirectory(logs);
            AppLog.Initialize(logs);
            // Worker log is seiri.log in a child process; parent owns UI heartbeats.
            AppLog.Write($"TaggerWorker starting pid={Environment.ProcessId} home={home} provider={_provider}");

            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = new UTF8Encoding(false);
            _out = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false))
            {
                AutoFlush = true,
                NewLine = "\n"
            };

            using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            string? line;
            var sawHello = false;
            while ((line = await stdin.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                if (!TaggerProtocol.TryRead(line, out var op, out var json))
                {
                    continue;
                }

                if (!sawHello)
                {
                    if (!op.Equals(TaggerProtocol.Hello, StringComparison.OrdinalIgnoreCase))
                    {
                        Send(new TaggerFatal { Message = "First message must be hello." });
                        return 1;
                    }

                    var hello = TaggerProtocol.Deserialize<TaggerHello>(json);
                    await HelloAsync(hello).ConfigureAwait(false);
                    sawHello = true;
                    continue;
                }

                if (op.Equals(TaggerProtocol.Bye, StringComparison.OrdinalIgnoreCase)
                    || op.Equals(TaggerProtocol.Cancel, StringComparison.OrdinalIgnoreCase))
                {
                    AppLog.Write($"TaggerWorker {op}");
                    break;
                }

                if (op.Equals(TaggerProtocol.Tag, StringComparison.OrdinalIgnoreCase))
                {
                    var tag = TaggerProtocol.Deserialize<TaggerTag>(json);
                    await TagOneAsync(tag).ConfigureAwait(false);
                    continue;
                }
            }

            await DisposeTaggersAsync().ConfigureAwait(false);
            AppLog.Write("TaggerWorker exit 0");
            AppLog.Flush();
            return 0;
        }
        catch (Exception ex)
        {
            try
            {
                AppLog.Fatal("TaggerWorker", ex);
                Send(new TaggerFatal { Message = ex.Message });
            }
            catch
            {
            }

            AppLog.Flush();
            return 1;
        }
    }

    private static async Task HelloAsync(TaggerHello hello)
    {
        if (!string.IsNullOrWhiteSpace(hello.AppHome))
        {
            var logs = Path.Combine(hello.AppHome, "logs");
            Directory.CreateDirectory(logs);
            AppLog.Initialize(logs);
        }

        var home = string.IsNullOrWhiteSpace(hello.AppHome) ? AppContext.BaseDirectory : hello.AppHome;
        _modelsDirectory = Path.Combine(home, "models");
        _provider = string.IsNullOrWhiteSpace(hello.Provider) ? _provider : hello.Provider;
        _maxTags = Math.Clamp(hello.MaxTags <= 0 ? 128 : hello.MaxTags, 1, 128);

        if (hello.Models.Count == 0)
        {
            throw new InvalidOperationException("hello must list at least one model.");
        }

        await DisposeTaggersAsync().ConfigureAwait(false);
        var ready = new TaggerReady { Pid = Environment.ProcessId };
        foreach (var model in hello.Models)
        {
            var entry = new ModelCatalogEntry
            {
                Id = model.Id,
                Preprocess = string.IsNullOrWhiteSpace(model.Preprocess) ? "WdV3" : model.Preprocess
            };
            var tagger = new OnnxTagger(entry, _modelsDirectory, _provider);
            await tagger.EnsureReadyAsync().ConfigureAwait(false);
            Taggers.Add((tagger, model));
            ready.Models.Add(new TaggerReadyModel
            {
                Id = tagger.Id,
                Provider = ExecutionProviders.Describe(tagger.IsDirectMl)
            });
        }

        Send(ready);
        AppLog.Heartbeat($"worker ready models={string.Join(',', ready.Models.Select(m => $"{m.Id}:{m.Provider}"))}");
    }

    private static async Task TagOneAsync(TaggerTag request)
    {
        var path = request.Path;
        var id = string.IsNullOrWhiteSpace(request.Id) ? path : request.Id;
        var fileName = Path.GetFileName(path);
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                Send(new TaggerFail
                {
                    Id = id,
                    FileName = fileName,
                    Message = $"Image not found: {path}",
                    Retryable = false
                });
                return;
            }

            var image = await CpuImageLoader.LoadScaledAsync(path, 448).ConfigureAwait(false);
            Send(new TaggerDecoded
            {
                Id = id,
                FileName = fileName,
                Width = image.Width,
                Height = image.Height
            });

            var results = new List<TagResult>();
            foreach (var (tagger, model) in Taggers)
            {
                var options = new TaggerOptions
                {
                    GeneralThreshold = model.General,
                    CharacterThreshold = model.Character,
                    MaxTags = _maxTags
                };
                AppLog.Heartbeat($"infer-start {tagger.Id} {fileName}");
                results.Add(await tagger.TagAsync(image, options).ConfigureAwait(false));
                AppLog.Heartbeat($"infer-done {tagger.Id} {fileName}");
            }

            var merged = TagMerge.UnionMax(results, _maxTags);
            Send(new TaggerOk
            {
                Id = id,
                FileName = fileName,
                Rating = merged.Rating,
                Tags = [.. merged.AllScored()]
            });
        }
        catch (Exception ex)
        {
            AppLog.Error($"tag {path}", ex);
            var sessionDead = IsSessionDead(ex);
            Send(new TaggerFail
            {
                Id = id,
                FileName = fileName,
                Message = ex.Message,
                Retryable = sessionDead
            });
        }
    }

    private static async Task DisposeTaggersAsync()
    {
        foreach (var (tagger, _) in Taggers)
        {
            try
            {
                await tagger.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppLog.Error("dispose tagger", ex);
            }
        }

        Taggers.Clear();
    }

    private static void Send(object message)
    {
        var line = TaggerProtocol.Write(message);
        lock (SendLock)
        {
            _out?.WriteLine(line);
            _out?.Flush();
        }
    }

    private static string? ReadArg(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static bool IsSessionDead(Exception ex)
    {
        var text = ex.ToString();
        return text.Contains("session", StringComparison.OrdinalIgnoreCase)
            && (text.Contains("invalid", StringComparison.OrdinalIgnoreCase)
                || text.Contains("disposed", StringComparison.OrdinalIgnoreCase)
                || text.Contains("DML", StringComparison.OrdinalIgnoreCase));
    }
}

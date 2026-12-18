using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Meddle.Plugin.Models.Composer;

/// <summary>Everything composition functions need besides their input</summary>
public sealed record ExportContext(
    SqPack.SqPack Pack,
    Configuration.ExportConfiguration Config,
    string OutDir,
    string CacheDir,
    ComposerCache Assets,
    ComposeMemo Memo,
    CancellationToken CancellationToken,
    ILoggerFactory LoggerFactory,
    ILogger Logger)
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        IncludeFields = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        WriteIndented = true,
        Converters = { new IntPtrSerializer(), new TransformSerializer() },
    };

    public static ExportContext Create(SqPack.SqPack pack, Configuration.ExportConfiguration config, string outDir,
                                       CancellationToken cancellationToken, ILoggerFactory loggerFactory)
    {
        Directory.CreateDirectory(outDir);
        var cacheDir = Path.Combine(outDir, "cache");
        Directory.CreateDirectory(cacheDir);
        var assets = new ComposerCache(pack, cacheDir, config, loggerFactory);
        return new ExportContext(pack, config, outDir, cacheDir, assets, new ComposeMemo(), cancellationToken, loggerFactory,
                                 loggerFactory.CreateLogger<ExportContext>());
    }

    /// <summary>Same context logging under the category of the function group it is handed to</summary>
    public ExportContext WithLogger(Type type) => this with {Logger = LoggerFactory.CreateLogger(type)};
}

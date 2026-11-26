using Meddle.Plugin.Models.Composer;
using Microsoft.Extensions.Logging;

namespace Meddle.Plugin.Services;

public class ComposerFactory : IService
{
    private readonly SqPack.SqPack pack;
    private readonly ILoggerFactory loggerFactory;

    public ComposerFactory(SqPack.SqPack pack, ILoggerFactory loggerFactory)
    {
        this.pack = pack;
        this.loggerFactory = loggerFactory;
    }

    public ExportContext CreateContext(string outDir,
                                       Configuration.ExportConfiguration exportConfig,
                                       CancellationToken cancellationToken = default)
    {
        return ExportContext.Create(pack, exportConfig, outDir, cancellationToken, loggerFactory);
    }
}

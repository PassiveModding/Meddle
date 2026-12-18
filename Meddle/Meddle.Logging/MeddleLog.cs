using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meddle.Logging;

/// <summary>Logger source for the Meddle libraries, silent until the host installs a factory with <see cref="Use"/></summary>
public static class MeddleLog
{
    private static volatile ILoggerFactory Factory = NullLoggerFactory.Instance;

    /// <summary>Silent when created before <see cref="Use"/>, so create loggers per instance rather than in static fields</summary>
    public static ILogger GetLogger<T>() => Factory.CreateLogger<T>();

    /// <summary>For static classes, which cannot be type arguments</summary>
    public static ILogger GetLogger(Type type) => Factory.CreateLogger(type);

    public static void Use(ILoggerFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        Factory = factory;
    }
}

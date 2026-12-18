using System.Collections.Concurrent;
using Meddle.Formats;
using Meddle.Formats.Files;
using Meddle.Formats.Files.MdlFile;
using Meddle.Formats.Files.MtrlFile;
using Meddle.Formats.Helpers;
using Meddle.Plugin.Services;
using Meddle.Utils.Helpers;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Meddle.Plugin.Models.Composer;

public class ComposerCache
{
    private static readonly string[] ArrayTexturePaths =
    [
        "chara/common/texture/sphere_d_array",
        "chara/common/texture/tile_norm_array",
        "chara/common/texture/tile_orb_array",
        "bgcommon/texture/sphere_d_array",
        "bgcommon/nature/detail/texture/detail_d_array",
        "bgcommon/nature/detail/texture/detail_n_array",
    ];

    private readonly PbdFile defaultPbdFile;
    private readonly ConcurrentDictionary<string, ShaderPackage> shpkCache = new();
    private readonly ConcurrentDictionary<string, RefCounter<MtrlFile>> mtrlCache = new();
    private readonly ConcurrentDictionary<string, string> mtrlPathCache = new();
    private readonly ConcurrentDictionary<string, PbdFile> pbdCache = new();
    private readonly ConcurrentDictionary<string, RefCounter<MdlFile>> mdlCache = new();
    private readonly ConcurrentDictionary<string, byte> sklbCache = new();

    private sealed class RefCounter<T>(T obj)
    {
        public T Object { get; } = obj;
        public DateTime LastAccess { get; set; } = DateTime.UtcNow;
    }
    
    private readonly SqPack.SqPack pack;
    private readonly string cacheDir;
    private readonly Configuration.ExportConfiguration exportConfig;
    private readonly ILogger logger;

    private readonly ModdedPathMapper pathMapper = Plugin.PathService.CreateMapper();

    public ComposerCache(SqPack.SqPack pack, string cacheDir, Configuration.ExportConfiguration exportConfig, ILoggerFactory loggerFactory)
    {
        this.logger = loggerFactory.CreateLogger<ComposerCache>();
        this.pack = pack;
        this.cacheDir = cacheDir;
        this.exportConfig = exportConfig;
        defaultPbdFile = GetPbdFile("chara/xls/boneDeformer/human.pbd");
    }
    
    public PbdFile GetDefaultPbdFile()
    {
        return defaultPbdFile;
    }
    
    public PbdFile GetPbdFile(string path)
    {
        var item = pbdCache.GetOrAdd(path, key =>
        {
            var pbdData = pack.GetFileOrReadFromDisk(key);
            if (pbdData == null) throw new Exception($"Failed to load pbd file: {key}");

            if (exportConfig.CacheFileTypes.HasFlag(CacheFileType.Pbd))
            {
                CacheFile(key);
            }
            
            return new PbdFile(pbdData);
        });
        
        return item;
    }
    
    
    private bool arrayTexturesSaved;
    public void SaveArrayTextures()
    {
        if (arrayTexturesSaved) return;
        arrayTexturesSaved = true;
        
        var outDir = Path.Combine(cacheDir, "array_textures");
        Directory.CreateDirectory(outDir);
        foreach (var gamePath in ArrayTexturePaths)
        {
            SaveArrayTexture(outDir, gamePath);
        }
    }

    // writes each slice as a png and all slices stacked into one vertical png
    private void SaveArrayTexture(string outDir, string gamePath)
    {
        var data = pack.GetFileOrReadFromDisk($"{gamePath}.tex");
        if (data == null) throw new Exception($"Failed to load texture: {gamePath}");
        var texFile = new TexFile(data);

        var fileName = Path.GetFileName(gamePath);
        var sliceDir = Path.Combine(outDir, gamePath);
        Directory.CreateDirectory(sliceDir);

        var width = texFile.Header.Width;
        var height = texFile.Header.Height;
        var arraySize = texFile.Header.CalculatedArraySize;
        var sliceBytes = width * height * 4;
        var totalBytes = (long)sliceBytes * arraySize;
        if (totalBytes > int.MaxValue)
        {
            throw new InvalidDataException($"Array texture too large: {gamePath} {width}x{height}x{arraySize}");
        }

        using var combined = new SKBitmap(width, height * arraySize, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var pixels = combined.GetPixelSpan();
        if (pixels.Length != totalBytes)
        {
            throw new InvalidDataException($"Unexpected bitmap size for {gamePath}: {pixels.Length} != {totalBytes}");
        }

        for (var i = 0; i < arraySize; i++)
        {
            var rgba = ImageUtils.GetRgbaImage(texFile, i, 0, 0).Data;
            if (rgba.Length != sliceBytes)
            {
                throw new InvalidDataException(
                    $"Unexpected slice {i} of {gamePath}: {rgba.Length} bytes, expected {sliceBytes}");
            }

            using (var slice = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul))
            {
                rgba.CopyTo(slice.GetPixelSpan());
                using var sliceStream = File.Create(Path.Combine(sliceDir, $"{fileName}.{i}.png"));
                slice.Encode(sliceStream, SKEncodedImageFormat.Png, 100);
            }

            rgba.CopyTo(pixels.Slice(i * sliceBytes, sliceBytes));
        }

        var combinedImagePath = Path.Combine(sliceDir, $"{fileName}.{width}x{height}.vertical.png");
        using (var stream = File.Create(combinedImagePath))
        {
            combined.Encode(stream, SKEncodedImageFormat.Png, 100);
        }
    }
    
    public MdlFile GetMdlFile(string path)
    {
        var item = mdlCache.GetOrAdd(path, key =>
        {
            var mdlData = pack.GetFileOrReadFromDisk(path);
            if (mdlData == null) throw new Exception($"Failed to load model file: {path}");
            var mdlFile = new MdlFile(mdlData);
            
            if (exportConfig.CacheFileTypes.HasFlag(CacheFileType.Mdl))
            {
                CacheFile(path);
            }
            
            if (mdlCache.Count > 1000)
            {
                var toRemove = mdlCache.OrderBy(x => x.Value.LastAccess).First();
                mdlCache.TryRemove(toRemove.Key, out _);
                logger.LogDebug("Evicting model file: {Path}", toRemove.Key);
            }
            
            return new RefCounter<MdlFile>(mdlFile);
        });
        
        item.LastAccess = DateTime.UtcNow;
        return item.Object;
    }
    
    public MtrlFile GetMtrlFile(string path, out string? cachePath)
    {
        var item = mtrlCache.GetOrAdd(path, key =>
        {
            var mtrlData = pack.GetFileOrReadFromDisk(path);
            if (mtrlData == null) throw new Exception($"Failed to load material file: {path}");
            var mtrlFile = new MtrlFile(mtrlData);
            
            if (exportConfig.CacheFileTypes.HasFlag(CacheFileType.Mtrl))
            {
                var cachePath = CacheFile(path);
                mtrlPathCache.TryAdd(path, cachePath);
            }
            
            if (mtrlCache.Count > 1000)
            {
                // evict least recently accessed
                var toRemove = mtrlCache.OrderBy(x => x.Value.LastAccess).First();
                mtrlCache.TryRemove(toRemove.Key, out _);
                logger.LogDebug("Evicting material file: {Path}", toRemove.Key);
            }
            
            return new RefCounter<MtrlFile>(mtrlFile);
        });
        
        cachePath = mtrlPathCache.GetValueOrDefault(path);
        
        item.LastAccess = DateTime.UtcNow;
        return item.Object;
    }
    
    public ShaderPackage GetShaderPackage(string shpkName, string? resolvedPath = null)
    {
        // modded shpks resolve to a disk path, keyed separately so they don't shadow the vanilla one
        var shpkPath = !string.IsNullOrEmpty(resolvedPath) && Path.IsPathRooted(resolvedPath.TrimHandlePath())
                           ? resolvedPath
                           : $"shader/sm5/shpk/{shpkName}";
        return shpkCache.GetOrAdd(shpkPath, key =>
        {
            var shpkData = pack.GetFileOrReadFromDisk(key);
            if (shpkData == null) throw new Exception($"Failed to load shader package file: {key}");
            var shpkFile = new ShpkFile(shpkData);
            
            if (exportConfig.CacheFileTypes.HasFlag(CacheFileType.Shpk))
            {
                CacheFile(key);
            }
            
            return new ShaderPackage(shpkFile, shpkName);
        });
    }

    private string GetCacheFilePath(string fullPath)
    {
        var cleanPath = fullPath.TrimHandlePath();
        var rooted = Path.IsPathRooted(cleanPath);

        // modded files are stored in a separate directory to prevent conflict if the same file is modded and unmodded.
        var basePath = rooted ? Path.Combine(cacheDir, "modded") : cacheDir;
        if (rooted)
        {
            cleanPath = pathMapper.GetRelativePath(cleanPath);
        }

        const int maxCharacters = 255;
        var charactersAvailable = maxCharacters - basePath.Length;
        var len = cleanPath.Length + 5; // +5 is only because we may add a suffix.
        if (len >= charactersAvailable)
        {
            // Trim path to a suitable length for the cache directory if it exceeds the max length.
            var parts = cleanPath.Replace('\\', '/').Split('/');
            var dirHash = Crc32.GetHash(string.Join("/", parts[..^1]));
            var fileName = parts[^1];
            
            var trimmed = $"{dirHash}/{fileName}";
            logger.LogDebug("Cache path too long ({Length} > {Available}), using hash: {Trimmed} for {FullPath}", len, charactersAvailable, trimmed, fullPath);
            cleanPath = trimmed;
        }
        
        var cachePath = Path.Combine(basePath, cleanPath);
        return cachePath;
    }
    
    private string CacheFile(string fullPath)
    {
       var cachePath = GetCacheFilePath(fullPath);
        
        if (File.Exists(cachePath)) return cachePath;
        
        var fileData = pack.GetFileOrReadFromDisk(fullPath);
        if (fileData == null) throw new Exception($"Failed to load file: {fullPath}");
        
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        File.WriteAllBytes(cachePath, fileData);
        return cachePath;
    }
    
    public void CacheSklb(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        if (!exportConfig.CacheFileTypes.HasFlag(CacheFileType.Sklb)) return;
        if (!sklbCache.TryAdd(path, 0)) return;

        try
        {
            var data = pack.GetFileOrReadFromDisk(path);
            if (data == null)
            {
                logger.LogWarning("Failed to load sklb file: {Path}", path);
                return;
            }

            var cachePath = GetCacheFilePath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            if (!File.Exists(cachePath))
            {
                File.WriteAllBytes(cachePath, data);
            }
        }
        catch (Exception e)
        {
            logger.LogError(e, "Failed to cache sklb for {Path}", path);
        }
    }

    public string CacheTexture(string fullPath)
    {
        var cachePath = GetCacheFilePath(fullPath);
        var pngCachePath = cachePath + ".png";
        
        // inner skip if the png cache exists.
        if (File.Exists(pngCachePath)) return pngCachePath;
        
        var fileData = pack.GetFileOrReadFromDisk(fullPath);
        if (fileData == null) throw new Exception($"Failed to load file: {fullPath}");
        
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);

        if (exportConfig.CacheFileTypes.HasFlag(CacheFileType.Tex))
        {
            File.WriteAllBytes(cachePath, fileData);
        }
        
        var tex = new TexFile(fileData);
        if (tex.Header.Type.HasFlag(TexFile.Attribute.TextureTypeCube))
        {
            // Export each cube face
            var basePath = Path.Combine(
                Path.GetDirectoryName(cachePath)!,
                Path.GetFileNameWithoutExtension(cachePath)
            );
        
            var faceNames = new[] { "px", "nx", "py", "ny", "pz", "nz" };
            for (int face = 0; face < 6; face++)
            {
                var (rgba, width, height) = ImageUtils.GetRgbaImage(tex, face, 0, 0);
                var data = ImageUtils.RgbaAsPng(rgba, width, height);
                var facePath = $"{basePath}_{faceNames[face]}.png";
                File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(cachePath)!, facePath), data);
            }
        
            return basePath; // Return base path since multiple files were created
        }
        
        var texture = tex.ToResource().ToTexture();
        using var memoryStream = new MemoryStream();
        using (var bitmap = texture.Bitmap)
        {
            bitmap.Encode(memoryStream, SKEncodedImageFormat.Png, 100);
        }
        var textureBytes = memoryStream.ToArray();
        File.WriteAllBytes(pngCachePath, textureBytes);
        return pngCachePath;
    }
}

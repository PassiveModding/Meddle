using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meddle.Formats;
using Meddle.Formats.Constants;
using Meddle.Formats.Files.MtrlFile;
using Meddle.Formats.Helpers;
using Meddle.Plugin.Models.Layout;
using Meddle.Plugin.Utils;
using Meddle.Utils;
using Meddle.Utils.Files.Structs.Material;
using Microsoft.Extensions.Logging;
using SharpGLTF.Materials;
using SkiaSharp;
using Exception = System.Exception;

namespace Meddle.Plugin.Models.Composer;

public static class MaterialComposeUtil
{
    public static readonly HashSet<string> FailedConstants = new();

    public static MaterialBuilder ComposeMaterial(ExportContext ctx, string mtrlPath,
                                                  ParsedMaterialInfo? materialInfo = null,
                                                  IStainableInstance? stainInstance = null,
                                                  ParsedCharacterInfo? characterInfo = null)
    {
        var mtrlFile = ctx.Assets.GetMtrlFile(mtrlPath, out var mtrlCachePath);
        var shaderPackage = ctx.Assets.GetShaderPackage(mtrlFile.GetShaderPackageName(), materialInfo?.ShpkPath);
        var (props, textureUsage) = ShaderProperties(ctx.Logger, mtrlFile, mtrlPath, shaderPackage);

        void Add(IEnumerable<(string Key, object Value)> items)
        {
            foreach (var (key, value) in items)
            {
                props[key] = value;
            }
        }

        string Relative(string path) => Path.GetRelativePath(ctx.CacheDir, path);

        if (stainInstance != null)
        {
            Add(StainProperties(stainInstance));
        }

        if (mtrlCachePath != null)
        {
            props["MtrlCachePath"] = Relative(mtrlCachePath);
        }

        if (characterInfo != null)
        {
            Add(CharacterProperties(characterInfo));
        }

        if (materialInfo != null)
        {
            // kinda janky, but we set skin data first so that the keys are still available to be overridden by the main material info.
            if (materialInfo.RenderMaterialOutput != null)
            {
                var render = materialInfo.RenderMaterialOutput;
                if (render.DecalTexturePath != null)
                {
                    var decalCachePath = TryCacheTexture(ctx, render.DecalTexturePath, "Decal", mtrlPath);
                    if (decalCachePath != null)
                    {
                        props["Decal_PngCachePath"] = Relative(decalCachePath);
                        props["DecalPath"] = render.DecalTexturePath;
                    }
                }
                else if (render.DecalTexture != null)
                {
                    var tex = render.DecalTexture;
                    var decalCachePath = SaveInMemoryTex(ctx, tex, "decals", mtrlPath, materialInfo.Shpk);
                    props["Decal_PngCachePath"] = Relative(decalCachePath);
                    props["DecalPath"] = $"InMemoryTexture_{tex.GetHashCode()}";
                }

                foreach (var texture in render.SkinMaterialTextures)
                {
                    var fullPath = texture.TexturePath;
                    var match = materialInfo.Textures.FirstOrDefault(x => x.Path.GamePath == texture.TexturePathFromMaterial);
                    if (match != null)
                    {
                        fullPath = match.Path.FullPath;
                    }

                    var cachePath = TryCacheTexture(ctx, fullPath, "Skin", mtrlPath);
                    if (cachePath != null && shaderPackage.Textures.TryGetValue(texture.TargetSamplerCrc, out var samplerName))
                    {
                        props[$"{samplerName}"] = texture.TexturePath;
                        props[$"{samplerName}_PngCachePath"] = Relative(cachePath);
                    }
                }
            }

            Add(MaterialInfoProperties(materialInfo));
            if (materialInfo.ColorTable != null)
            {
                Add(ColorTableProperties(materialInfo.ColorTable));
                if (materialInfo.ColorTable is ColorTableSet colorTableSet)
                {
                    var colorTablePath = SaveInMemoryTex(ctx, colorTableSet.ColorTable.ToTexture(), "color_tables", mtrlPath, materialInfo.Shpk);
                    props["ColorTable_PngCachePath"] = Relative(colorTablePath);
                }
                else if (materialInfo.ColorTable is LegacyColorTableSet legacyColorTableSet)
                {
                    var colorTablePath = SaveInMemoryTex(ctx, legacyColorTableSet.ColorTable.ToTexture(), "color_tables", mtrlPath, materialInfo.Shpk);
                    props["LegacyColorTable_PngCachePath"] = Relative(colorTablePath);
                }
            }
        }

        var materialName = materialInfo != null
            ? $"{Path.GetFileNameWithoutExtension(materialInfo.Path.GamePath)}_{materialInfo.Shpk}"
            : $"{Path.GetFileNameWithoutExtension(mtrlPath)}_{mtrlFile.GetShaderPackageName()}";

        foreach (var (usage, path) in textureUsage)
        {
            var fullPath = path.FullPath;
            var match = materialInfo?.Textures.FirstOrDefault(x => x.Path.GamePath == path.GamePath);
            if (match != null)
            {
                fullPath = match.Path.FullPath;
            }

            var cachePath = TryCacheTexture(ctx, fullPath, usage, mtrlPath);
            if (cachePath == null) continue;

            props[$"{usage}_PngCachePath"] = Relative(cachePath);
        }

        return new MaterialBuilder(materialName)
        {
            Extras = JsonNode.Parse(JsonSerializer.Serialize(props, ExportContext.JsonOptions))!
        };
    }

    private static (Dictionary<string, object> Props, Dictionary<string, HandleString> TextureUsage) ShaderProperties(ILogger logger, MtrlFile mtrlFile, string mtrlPath, ShaderPackage shaderPackage)
    {
        var shaderKeys = new Dictionary<uint, uint>();
        foreach (var (key, value) in shaderPackage.DefaultKeyValues)
        {
            shaderKeys[key] = value;
        }

        foreach (var key in mtrlFile.ShaderKeys)
        {
            shaderKeys[key.Category] = key.Value;
        }

        var mtrlConstants = new Dictionary<uint, float[]>();
        foreach (var shpkConstant in shaderPackage.MaterialConstants)
        {
            mtrlConstants[(uint)shpkConstant.Key] = shpkConstant.Value.ToArray();
        }

        foreach (var constant in mtrlFile.Constants)
        {
            var id = constant.ConstantId;
            var index = constant.ValueOffset / 4;
            var count = constant.ValueSize / 4;
            var buf = new List<uint>(128);
            var logOutOfBounds = false;
            for (var j = 0; j < count; j++)
            {
                if (mtrlFile.ShaderValues.Length <= index + j)
                {
                    logOutOfBounds = true;
                    break;
                }

                buf.Add(mtrlFile.ShaderValues[index + j]);
            }

            // even if duplicate, last probably takes precedence
            mtrlConstants[id] = MemoryMarshal.Cast<uint, float>(buf.ToArray()).ToArray();
            if (logOutOfBounds)
            {
                logger.LogWarning("Material constant {Id} out of bounds for {MtrlPath}, {IndexAndCount} greater than {ShaderValuesLength}, [{Values}]",
                                  id, mtrlPath, (index, count), mtrlFile.ShaderValues.Length, string.Join(", ", buf));
            }
        }

        var textureUsage = new Dictionary<string, HandleString>();
        var texturePaths = mtrlFile.GetTexturePaths();
        foreach (var sampler in mtrlFile.Samplers)
        {
            if (sampler.TextureIndex == byte.MaxValue) continue;
            if (mtrlFile.TextureOffsets.Length <= sampler.TextureIndex)
            {
                throw new Exception($"Texture index {sampler.TextureIndex} out of bounds for {mtrlPath}");
            }

            var textureInfo = mtrlFile.TextureOffsets[sampler.TextureIndex];
            if (!texturePaths.TryGetValue(textureInfo.Offset, out var gamePath))
            {
                throw new Exception($"Texture offset {textureInfo.Offset} not found in {mtrlPath}");
            }

            if (!shaderPackage.ResourceKeys.TryGetValue(sampler.SamplerId, out var usage))
            {
                logger.LogWarning("Texture sampler usage {SamplerId} not found in {MtrlPath}, {GamePath}", sampler.SamplerId, mtrlPath, gamePath);
                continue;
            }

            textureUsage[usage] = gamePath;
        }

        var props = new Dictionary<string, object>
        {
            ["ShaderPackage"] = shaderPackage.Name,
            ["Material"] = mtrlPath,
            ["RenderBackfaces"] = (mtrlFile.ShaderHeader.Flags & (uint)ShaderFlags.HideBackfaces) == 0,
            ["IsTransparent"] = (mtrlFile.ShaderHeader.Flags & (uint)ShaderFlags.EnableTranslucency) != 0,
        };

        var constants = Names.GetConstants();
        foreach (var (category, value) in shaderKeys)
        {
            var keyMatch = constants.GetValueOrDefault(category);
            var valMatch = constants.GetValueOrDefault(value);
            props[keyMatch != null ? keyMatch.Value : $"0x{category:X8}"] = valMatch != null ? valMatch.Value : $"0x{value:X8}";

            if (keyMatch is null or Names.StubName)
            {
                FailedConstants.Add($"0x{category:X8}");
            }

            if (valMatch is null or Names.StubName)
            {
                FailedConstants.Add($"0x{value:X8}");
            }
        }

        foreach (var (constant, value) in mtrlConstants)
        {
            var keyMatch = constants.GetValueOrDefault(constant);
            props[keyMatch != null ? keyMatch.Value : $"0x{constant:X8}"] = value;
        }

        foreach (var (usage, path) in textureUsage)
        {
            props[usage] = path.GamePath;
            props[$"{usage}_FullPath"] = path.FullPath;
        }

        return (props, textureUsage);
    }

    private static IEnumerable<(string Key, object Value)> CharacterProperties(ParsedCharacterInfo characterInfo)
    {
        var customizeData = characterInfo.CustomizeData;
        var customizeParameter = characterInfo.CustomizeParameter;

        if (customizeData != null)
        {
            yield return ("Highlights", customizeData.Highlights);
            yield return ("LipStick", customizeData.LipStick);
            yield return ("FacePaintReversed", customizeData.FacePaintReversed);
            yield return ("CustomizeData", JsonNode.Parse(JsonSerializer.Serialize(customizeData, ExportContext.JsonOptions))!);
        }

        if (customizeParameter != null)
        {
            yield return ("LeftIrisColor", customizeParameter.LeftColor.AsFloatArray());
            yield return ("RightIrisColor", customizeParameter.RightColor.AsFloatArray());
            yield return ("MainColor", customizeParameter.MainColor.AsFloatArray());
            yield return ("SkinColor", customizeParameter.SkinColor.AsFloatArray());
            yield return ("MeshColor", customizeParameter.MeshColor.AsFloatArray());
            yield return ("LipColor", customizeParameter.LipColor.AsFloatArray());
            yield return ("FacePaintUVOffset", customizeParameter.FacePaintUvOffset);
            yield return ("FacePaintUVMultiplier", customizeParameter.FacePaintUvMultiplier);
            yield return ("MuscleTone", customizeParameter.MuscleTone);
            yield return ("OptionColor", customizeParameter.OptionColor.AsFloatArray());
            yield return ("DecalColor", customizeParameter.DecalColor.AsFloatArray());
            yield return ("CustomizeParameters", JsonNode.Parse(JsonSerializer.Serialize(customizeParameter, ExportContext.JsonOptions))!);
        }
    }

    private static IEnumerable<(string Key, object Value)> StainProperties(IStainableInstance instance)
    {
        if (instance is {Stain: not null} stainInstance && stainInstance.Stain.RowId != 0)
        {
            yield return ("StainColor", stainInstance.Stain.Color.AsFloatArray());
            yield return ("StainId", stainInstance.Stain.RowId);
        }
    }

    private static IEnumerable<(string Key, object Value)> ColorTableProperties(IColorTableSet colorTableSet)
    {
        if (colorTableSet is ColorTableSet colorTable)
        {
            yield return ("ColorTable", JsonNode.Parse(JsonSerializer.Serialize(colorTable.ToObject(), ExportContext.JsonOptions))!);
        }
        else if (colorTableSet is LegacyColorTableSet legacyColorTable)
        {
            yield return ("LegacyColorTable", JsonNode.Parse(JsonSerializer.Serialize(legacyColorTable.ToObject(), ExportContext.JsonOptions))!);
        }
    }

    private static IEnumerable<(string Key, object Value)> MaterialInfoProperties(ParsedMaterialInfo materialInfo)
    {
        if (materialInfo.Stain0 != null)
        {
            yield return ("Stain0Id", materialInfo.Stain0.RowId);
            yield return ("Stain0Name", materialInfo.Stain0.Name);
        }

        if (materialInfo.Stain1 != null)
        {
            yield return ("Stain1Id", materialInfo.Stain1.RowId);
            yield return ("Stain1Name", materialInfo.Stain1.Name);
        }
    }

    private static string? TryCacheTexture(ExportContext ctx, string fullPath, string usage, string mtrlPath)
    {
        try
        {
            return ctx.Assets.CacheTexture(fullPath);
        }
        catch (Exception e)
        {
            ctx.Logger.LogWarning(e, "Failed to cache {Usage} texture {Path} for material {Material}", usage, fullPath, mtrlPath);
            return null;
        }
    }

    private static string SaveInMemoryTex(ExportContext ctx, SkTexture tex, string type, string mtrlPath, string shpk)
    {
        var texCacheDir = Path.Combine(ctx.CacheDir, type);
        Directory.CreateDirectory(texCacheDir);
        using var bitmap = tex.Bitmap;
        var hash = System.Security.Cryptography.SHA256.HashData(bitmap.Bytes);
        var hashStr = Convert.ToHexStringLower(hash)[..8];
        var colorTablePath = Path.Combine(texCacheDir, $"{Path.GetFileNameWithoutExtension(mtrlPath)}_{shpk}_{hashStr}.png");
        if (!File.Exists(colorTablePath))
        {
            using var fileStream = new FileStream(colorTablePath, FileMode.Create, FileAccess.Write);
            using var skiaStream = new SKManagedWStream(fileStream);
            bitmap.Encode(skiaStream, SKEncodedImageFormat.Png, 100);
        }

        return colorTablePath;
    }
}

using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meddle.Formats.Files;
using Meddle.Formats.Files.MdlFile;
using Meddle.Formats.Helpers;
using Meddle.Plugin.Models.Layout;
using Meddle.Plugin.Models.Structs;
using Meddle.Plugin.UI.Layout;
using Meddle.Plugin.Utils;
using Meddle.Utils;
using Meddle.Utils.Export;
using Microsoft.Extensions.Logging;
using SharpGLTF.Geometry;
using SharpGLTF.Geometry.VertexTypes;
using SharpGLTF.Materials;
using SharpGLTF.Scenes;

namespace Meddle.Plugin.Models.Composer;

public static class InstanceComposeUtil
{
    private static void SaveScene(ExportContext ctx, SceneBuilder scene, string name)
    {
        var path = ctx.OutDir;
        try
        {
            ctx.Logger.LogInformation("Saving scene to {Path}", path);
            var modelRoot = scene.ToGltf2();
            ExportUtil.SaveAsType(modelRoot, ctx.Config.ExportType, path, name);
        }
        catch (Exception ex)
        {
            ctx.Logger.LogError(ex, "Failed to save scene to {Path}\n{Message}", path, ex.Message);
        }
    }
    
    private static void SaveRemainingScenes(ExportContext ctx, ParsedInstanceType groupKey, int lastSceneIdx, int totalInstances, Dictionary<SceneBuilder, SceneStats> scenes)
    {
        foreach (var (sceneBuilder, stats) in scenes)
        {
            if (stats is {Saved: false, Instances: > 0})
            {
                SaveScene(ctx, sceneBuilder, $"{groupKey}_{lastSceneIdx:D4}-{totalInstances:D4}");
                stats.Saved = true;
            }
        }
    }

    private sealed class SceneStats
    {
        public int Instances { get; set; }
        public bool Saved { get; set; }
    }
    
    private static void ComposeInstanceGroup(ExportContext ctx, IGrouping<ParsedInstanceType, ParsedInstance> group, ExportProgress progress)
    {
        ParsedInstanceType[] pagedGroups =
        [
            ParsedInstanceType.Character
        ];

        if (pagedGroups.Contains(group.Key))
        {
            var scenes = new Dictionary<SceneBuilder, SceneStats>();
            var scene = new SceneBuilder();
            scenes.Add(scene, new SceneStats());
            var lastSceneIdx = 0;
            var orderedInstances = group.OrderBy(x => x.Transform.Translation.LengthSquared()).ToArray();
            for (int i = 0; i < orderedInstances.Length; i++)
            {
                if (ctx.CancellationToken.IsCancellationRequested) break;
                progress.IncrementProgress();
                try
                {
                    if (ComposeInstance(ctx, orderedInstances[i], scene, progress) != null)
                    {
                        var stats = scenes[scene];
                        stats.Instances++;
                        if (stats.Instances > 100 || scene.Instances.Count > 100)
                        {
                            ctx.Logger.LogDebug("Saving scene {Key} {StartIdx:D4}-{EndIdx:D4} Instances: {Instances} Nodes: {Nodes}",
                                                group.Key, lastSceneIdx, i, stats.Instances, scene.Instances.Count);
                            SaveScene(ctx, scene, $"{group.Key}_{lastSceneIdx:D4}-{i:D4}");
                            scenes[scene].Saved = true;
                            lastSceneIdx = i;
        
                            scene = new SceneBuilder();
                            scenes.Add(scene, new SceneStats());
                        }
                    }
                }
                catch (Exception ex)
                { 
                    TryLogInstanceComposeError(ctx, orderedInstances[i], ex);
                }
            }
            
            SaveRemainingScenes(ctx, group.Key, lastSceneIdx, orderedInstances.Length, scenes);
        }
        else
        {
            var namedInstanceGroupings = group.GroupBy(x =>
            {
                if (x is ParsedBgPartsInstance bg)
                {
                    return bg.Path.GamePath;
                }
                if (x is ParsedSharedInstance sh)
                {
                    return sh.Path.GamePath;
                }
                if (x is ParsedTerrainInstance tr)
                {
                    return tr.Path.GamePath;
                }

                return string.Empty;
            }).ToList();
            
            var scenes = new Dictionary<SceneBuilder, SceneStats>();
            var scene = new SceneBuilder();
            scenes.Add(scene, new SceneStats());
            var lastSceneIdx = 0;
            for (var i = 0; i < namedInstanceGroupings.Count; i++)
            {
                if (ctx.CancellationToken.IsCancellationRequested) break;
                // compile all to scene, paging only at end of processing named groups
                var namedGroup = namedInstanceGroupings[i].ToArray();
                var stats = scenes[scene];
                for (var j = 0; j < namedGroup.Length; j++)
                {
                    if (ctx.CancellationToken.IsCancellationRequested) break;
                    progress.IncrementProgress();
                    try
                    {
                        if (ComposeInstance(ctx, namedGroup[j], scene, progress) != null)
                        {
                            stats.Instances++;
                        }
                    }
                    catch (Exception ex)
                    { 
                        TryLogInstanceComposeError(ctx, namedGroup[j], ex);
                    }
                }

                if (ctx.Memo.SceneMeshes.TryGetValue(scene, out var sceneMeshes))
                {
                    if (sceneMeshes.Count > 300)
                    {
                        SaveSceneGroup(i, ref scene, ref lastSceneIdx, stats, scenes);
                    }
                }
                else if (scene.Instances.Count > 100)
                {
                    SaveSceneGroup(i, ref scene, ref lastSceneIdx, stats, scenes);
                }
            }
            
            SaveRemainingScenes(ctx, group.Key, lastSceneIdx, namedInstanceGroupings.Count, scenes);
        }

        void SaveSceneGroup(int i, ref SceneBuilder scene, ref int lastSceneIdx, SceneStats stats, Dictionary<SceneBuilder, SceneStats> scenes)
        {
            ctx.Logger.LogDebug("Saving scene {Key} {StartIdx:D4}-{EndIdx:D4} Instances: {Instances} Nodes: {Nodes}",
                                group.Key, lastSceneIdx, i, stats.Instances, scene.Instances.Count);
            SaveScene(ctx, scene, $"{group.Key}_{lastSceneIdx:D4}-{i:D4}");
            scenes[scene].Saved = true;
            lastSceneIdx = i;

            scene = new SceneBuilder();
            scenes.Add(scene, new SceneStats());
        }
    }
    
    private static void TryLogInstanceComposeError(ExportContext ctx, ParsedInstance instance, Exception ex)
    {
        try
        {
            var blob = JsonSerializer.Serialize(instance, ExportContext.JsonOptions);
            ctx.Logger.LogError(ex,
                                "Failed to compose instance {instance} {instanceType}\n{Message}\b{Blob}",
                                instance.Id,
                                instance.Type,
                                ex.Message, blob);
        }
        catch (Exception ex2)
        {
            ctx.Logger.LogError(new AggregateException(ex, ex2),
                                "Failed to compose instance {instance} {instanceType}\n{Message}",
                                instance.Id,
                                instance.Type,
                                ex.Message);
        }
    }
    
    public static void Compose(ExportContext ctx, ParsedInstance[] instances, ProgressWrapper wrapper)
    {
        ctx = ctx.WithLogger(typeof(InstanceComposeUtil));
        try
        {
            var instanceBlob = JsonSerializer.Serialize(instances, ExportContext.JsonOptions);
            File.WriteAllText(Path.Combine(ctx.OutDir, "instance_blob.json"), instanceBlob);
        }
        catch (Exception ex)
        {
            ctx.Logger.LogError(ex, "Failed to save instance blob\n{Message}", ex.Message);
        }
        
        ctx.Assets.SaveArrayTextures();

        var instanceGroups = instances.GroupBy(x => x.Type);
        // place characters and shared last to reduce shifting in ui
        instanceGroups = instanceGroups
            .OrderByDescending(x => x.Key == ParsedInstanceType.Character)
            .ThenByDescending(x => x.Key == ParsedInstanceType.SharedGroup)
            .ThenBy(x => x.Key)
            .ToArray();
        
        wrapper.Progress = new ExportProgress(instances.Length, "Composing Instances");
        foreach (var group in instanceGroups)
        {
            if (ctx.CancellationToken.IsCancellationRequested) break;
            ctx.Logger.LogInformation("Composing instances of type {InstanceType} ({InstanceCount})", group.Key, group.Count());
            var groupProgress = new ExportProgress(group.Count(), $"Composing {group.Key}")
            {
                Parent = wrapper.Progress
            };
            wrapper.Progress.Children.Add(groupProgress);
            try
            {
                ComposeInstanceGroup(ctx, group, groupProgress);
            }
            catch (Exception ex)
            {
                ctx.Logger.LogError(ex, "Failed to compose instance group {InstanceType}\n{Message}", group.Key, ex.Message);
            }
            groupProgress.IsComplete = true;
        }
        
        ctx.Logger.LogInformation("Finished composing instances");
    }

    public static NodeBuilder? ComposeInstance(ExportContext ctx, ParsedInstance parsedInstance, SceneBuilder scene, ExportProgress rootProgress)
    {
        if (ctx.CancellationToken.IsCancellationRequested) return null;
        if (parsedInstance is ParsedLightInstance parsedLightInstance)
        {
            return ComposeLight(ctx, parsedLightInstance, scene);
        }

        if (parsedInstance is ParsedEnvLightInstance parsedEnvLightInstance)
        {
            return ComposeEnvLight(ctx, parsedEnvLightInstance, scene);
        }
        
        if (parsedInstance is ParsedTerrainInstance parsedTerrainInstance)
        {
            return ComposeTerrain(ctx, parsedTerrainInstance, scene, rootProgress);
        }
        
        if (parsedInstance is ParsedBgPartsInstance parsedBgPartsInstance)
        {
            return ComposeBgPartsInstance(ctx, parsedBgPartsInstance, scene);
        }
        
        if (parsedInstance is ParsedSharedInstance parsedSharedInstance)
        {
            return ComposeSharedInstance(ctx, parsedSharedInstance, scene, rootProgress);
        }
        
        if (parsedInstance is ParsedCharacterInstance parsedCharacterInstance)
        {
            return ComposeCharacterInstance(ctx, parsedCharacterInstance, scene, rootProgress);
        }
        
        if (parsedInstance is ParsedCameraInstance parsedCameraInstance)
        {
            return ComposeCameraInstance(ctx, parsedCameraInstance, scene);
        }

        if (parsedInstance is ParsedWorldDecalInstance parsedDecalInstance)
        {
            return ComposeDecalInstance(ctx, parsedDecalInstance, scene);
        }
        
        return null;
    }
    private static NodeBuilder ComposeDecalInstance(ExportContext ctx, ParsedWorldDecalInstance parsedWorldDecalInstance, SceneBuilder scene)
    {
        var root = new NodeBuilder($"{parsedWorldDecalInstance.Type}_{parsedWorldDecalInstance.Id}");
        var cachedDiffuse = Path.GetRelativePath(ctx.CacheDir, ctx.Assets.CacheTexture(parsedWorldDecalInstance.Diffuse.FullPath));
        var cachedNormal = Path.GetRelativePath(ctx.CacheDir, ctx.Assets.CacheTexture(parsedWorldDecalInstance.Normal.FullPath));
        var cachedSpecular = Path.GetRelativePath(ctx.CacheDir, ctx.Assets.CacheTexture(parsedWorldDecalInstance.Specular.FullPath));
        var decalData = new
        {
            DiffusePath = parsedWorldDecalInstance.Diffuse.FullPath,
            DiffuseCachePath = cachedDiffuse,
            NormalPath = parsedWorldDecalInstance.Normal.FullPath,
            NormalCachePath = cachedNormal,
            SpecularPath = parsedWorldDecalInstance.Specular.FullPath,
            SpecularCachePath = cachedSpecular,
        };
        
        root.Extras = JsonNode.Parse(JsonSerializer.Serialize(decalData, ExportContext.JsonOptions));
        root.SetLocalTransform(parsedWorldDecalInstance.Transform.AffineTransform, true);
        scene.AddNode(root);
        
        return root;
    }

    private static NodeBuilder ComposeCameraInstance(ExportContext ctx, ParsedCameraInstance parsedCameraInstance, SceneBuilder scene)
    {
        var perspective = new CameraBuilder.Perspective(aspectRatio: parsedCameraInstance.AspectRatio, fovy: parsedCameraInstance.FoV, znear: 0.01f, zfar: 1000f);
        var root = new NodeBuilder($"{parsedCameraInstance.Type}_{parsedCameraInstance.Id}")
        {
            LocalTransform = parsedCameraInstance.Transform.AffineTransform
                                                 .WithRotation(parsedCameraInstance.Rotation)
        };
        scene.AddCamera(perspective, root);
        
        // var target = new NodeBuilder($"{parsedCameraInstance.Type}_{parsedCameraInstance.Id}_Target")
        // {
        //     LocalTransform = new Transform(cam->LookAtVector, Quaternion.Identity, Vector3.One).AffineTransform
        // };
        // scene.AddNode(target);
        return root;
    }

    public static NodeBuilder? ComposeCharacterInstance(ExportContext ctx, ParsedCharacterInstance instance, SceneBuilder scene, ExportProgress rootProgress)
    {
        if (instance.CharacterInfo == null)
        {
            ctx.Logger.LogWarning("Character instance {InstanceId} has no character info", instance.Id);
            return null;
        }
                var root = new NodeBuilder($"{instance.Type}_{instance.Name}_{instance.Id}");
        
        var characterProgress = new ExportProgress(instance.CharacterInfo.Models.Count, "Character Meshes");
        rootProgress.Children.Add(characterProgress);
        
        try
        {
            var cTransform = instance.Transform.AffineTransform;

            if (instance.CharacterInfo.Attach.ExecuteType != 0)
            {
                var rootAttachInfo = instance.CharacterInfo.Attaches.FirstOrDefault(x => x.Attach.ExecuteType == 0);
                if (rootAttachInfo != null)
                {
                    cTransform = rootAttachInfo.Skeleton.Transform.AffineTransform;
                }
            }

            if (ctx.Config.PoseMode != SkeletonUtils.PoseMode.None)
            {
                // set scale to 1 since exporting with pose should already set this on the root bone.
                cTransform = cTransform.WithScale(Vector3.One);
            }

            CharacterComposeUtil.Compose(ctx, instance.CharacterInfo, scene, root, characterProgress, cTransform.Matrix);
            root.SetLocalTransform(cTransform, true);
        }
        finally
        {
            characterProgress.IsComplete = true;
        }
        return root;
    }
    
    public static NodeBuilder? ComposeSharedInstance(ExportContext ctx, ParsedSharedInstance instance, SceneBuilder scene, ExportProgress rootProgress)
    {
        var sharedGroupProgress = new ExportProgress(instance.Children.Count, "Shared Group");
        rootProgress.Children.Add(sharedGroupProgress);

        var extrasDict = new Dictionary<string, object>
        {
            { "Type", instance.Type.ToString() },
            { "Id", instance.Id },
            { "Path", instance.Path.GamePath },
        };
        
        string name = $"{instance.Type}";
        if (instance is ParsedHousingInstance ho)
        {
            name += $"_{ho.Name}";
            extrasDict.Add("Name", ho.Name);
        }
        else
        {
            name += $"_{instance.Path.GamePath}";
        }
        
        var root = new NodeBuilder(name);
        try 
        {        
            bool validChild = false;
            foreach (var child in instance.Children)
            {
                if (ctx.CancellationToken.IsCancellationRequested) break;
                var childNode = ComposeInstance(ctx, child, scene, sharedGroupProgress);
                if (childNode != null)
                {
                    root.AddNode(childNode);
                    validChild = true;
                }
            }
        
            if (!validChild) return null;
            root.SetLocalTransform(instance.Transform.AffineTransform
                                           .WithScale(Vector3.One), true);
            
            
            if (instance.Transform.Scale != Vector3.One)
            {
                ctx.Logger.LogDebug("Shared group {InstanceId} has non-unity scale {Scale}", instance.Id, instance.Transform.Scale);
                extrasDict.Add("RealScale", instance.Transform.Scale);
            }
            
            root.Extras = JsonNode.Parse(JsonSerializer.Serialize(extrasDict, ExportContext.JsonOptions));
            
            return root;
        } 
        finally
        {
            sharedGroupProgress.IsComplete = true;
        }
    }
    
    
    public static NodeBuilder? ComposeBgPartsInstance(ExportContext ctx, ParsedBgPartsInstance bgPartsInstance, SceneBuilder scene)
    {
        if (bgPartsInstance.IsVisible == false && ctx.Config.SkipHiddenBgParts)
        {
            ctx.Logger.LogDebug("BgParts instance {InstanceId} is not visible and export config is set to skip hidden", bgPartsInstance.Id);
            return null;
        }

        var sceneCache = ctx.Memo.SceneMeshes.GetValueOrDefault(scene, []);
        ctx.Memo.SceneMeshes[scene] = sceneCache;
        IMeshBuilder<MaterialBuilder>[]? meshes = null;
        if (bgPartsInstance is {ModelPtr: not null, Stain: null, BgChangeMaterial: null} && ctx.Memo.MeshBuilders.TryGetValue(bgPartsInstance.ModelPtr.Value, out meshes))
        {
            ctx.Logger.LogDebug("Using cached meshes for BgParts instance {InstanceId}", bgPartsInstance.Id);
        }

        if (meshes == null)
        {
            var mdlData = ctx.Pack.GetFileOrReadFromDisk(bgPartsInstance.Path.FullPath);
            if (mdlData == null)
            {
                ctx.Logger.LogWarning("Failed to load model file: {Path}", bgPartsInstance.Path.FullPath);
                return null;
            }

            var mdlFile = new MdlFile(mdlData);
            var bgChangeMaterial = bgPartsInstance.BgChangeMaterial;
            var fileMaterials = mdlFile.GetMaterialNames().Select(x => x.Value).ToArray();

            var materialBuilders = new List<MaterialBuilder>();
            for (var i = 0; i < fileMaterials.Length; i++)
            {
                string mtrlPath = fileMaterials[i];
                if (bgChangeMaterial != null && bgChangeMaterial.Value.BGChangeMaterialIndex == i)
                {
                    mtrlPath = bgChangeMaterial.Value.MaterialPath;
                }

                if (!ctx.Memo.BgPartMaterials.TryGetValue(mtrlPath, out var bgPartMtrlCache))
                {
                    bgPartMtrlCache = new Dictionary<int, MaterialBuilder>();
                    ctx.Memo.BgPartMaterials[mtrlPath] = bgPartMtrlCache;
                }

                if (bgPartMtrlCache.TryGetValue((int?)bgPartsInstance.Stain?.RowId ?? -1, out var cachedBuilder))
                {
                    materialBuilders.Add(cachedBuilder);
                }
                else
                {
                    var output = MaterialComposeUtil.ComposeMaterial(ctx, mtrlPath, stainInstance: bgPartsInstance);
                    materialBuilders.Add(output);
                }
            }

            var model = new Model(bgPartsInstance.Path.GamePath, mdlFile, null);
            var meshExports = ModelBuilder.BuildMeshes(model, materialBuilders, [], null, ctx.Config.CreateMeshBuilderOptions());
            meshes = meshExports.Select(x => x.Mesh).ToArray();
        }
        
        var root = new NodeBuilder($"{bgPartsInstance.Type}_{bgPartsInstance.Path.GamePath}")
        {
            Extras = JsonNode.Parse(JsonSerializer.Serialize(new
            {
                ModelPath = bgPartsInstance.Path.GamePath,
                ModelName = Path.GetFileNameWithoutExtension(bgPartsInstance.Path.FullPath),
                ModelType = bgPartsInstance.Type,
                IsVisible = bgPartsInstance.IsVisible,
            }, ExportContext.JsonOptions))
        };
        if (meshes.Length == 1)
        {
            var mesh = meshes[0];
            scene.AddRigidMesh(mesh, root);
            sceneCache.Add(mesh);
        }
        else
        {
            foreach (var mesh in meshes)
            {
                var meshNode = new NodeBuilder(mesh.Name);
                scene.AddRigidMesh(mesh, meshNode);
                root.AddNode(meshNode);
                sceneCache.Add(mesh);
            }

            scene.AddNode(root);
        }
        
        if (bgPartsInstance is {ModelPtr: not null, Stain: null, BgChangeMaterial: null})
        {
            ctx.Memo.MeshBuilders[bgPartsInstance.ModelPtr.Value] = meshes;
        }
        root.SetLocalTransform(bgPartsInstance.Transform.AffineTransform, false);
        return root;
    }
    
    
    public static NodeBuilder ComposeTerrain(ExportContext ctx, ParsedTerrainInstance terrainInstance, SceneBuilder scene, ExportProgress rootProgress)
    {
        var root = new NodeBuilder($"{terrainInstance.Type}_{terrainInstance.Path.GamePath}");
        var teraPath = $"{terrainInstance.Path.GamePath}/bgplate/terrain.tera";
        var teraData = ctx.Pack.GetFileOrReadFromDisk(teraPath);
        if (teraData == null) throw new Exception($"Failed to load terrain file: {teraPath}");
        var teraFile = new TeraFile(teraData);
        
        var terrainProgress = new ExportProgress((int)teraFile.Header.PlateCount, "Terrain Plates");
        rootProgress.Children.Add(terrainProgress);
        var terrainPlates = Enumerable.Range(0, (int)teraFile.Header.PlateCount)
            .Select(i =>
            {
                var platePos = teraFile.GetPlatePosition(i);
                return (i, platePos, Vector2.Distance(new Vector2(terrainInstance.SearchOrigin.X, terrainInstance.SearchOrigin.Z), new Vector2(platePos.X, platePos.Y)));
            })
            .OrderBy(x => x.Item3)
            .ToArray();

        foreach (var (i, platePos, distance) in terrainPlates)
        {
            if (ctx.CancellationToken.IsCancellationRequested) break;
            ctx.Logger.LogInformation("Parsing plate {Plate}", i);
            var plateTransform = new Transform(new Vector3(platePos.X, 0, platePos.Y), Quaternion.Identity, Vector3.One);
            if (ctx.Config.LimitTerrainExportRange)
            {
                var searchOrigin = terrainInstance.SearchOrigin;
                if (distance > ctx.Config.TerrainExportDistance)
                {
                    ctx.Logger.LogDebug("Skipping plate {Plate} at distance {Distance} from search origin {SearchOrigin} (limit: {Limit})",
                                        i, distance, searchOrigin, ctx.Config.TerrainExportDistance);
                    terrainProgress.IncrementProgress();
                    continue;
                }
            }
            var mdlPath = $"{terrainInstance.Path.GamePath}/bgplate/{i:D4}.mdl";
            var mdlData = ctx.Pack.GetFileOrReadFromDisk(mdlPath);
            if (mdlData == null)
            {
                throw new Exception($"Failed to load model file {mdlPath} returned null");
            }
            
            ctx.Logger.LogInformation("Loaded model {MdlPath}", mdlPath);
            var mdlFile = new MdlFile(mdlData);

            var materials = mdlFile.GetMaterialNames().Select(x => x.Value).ToArray();
            var materialBuilders = new List<MaterialBuilder>();
            foreach (var mtrlPath in materials)
            {
                if (!ctx.Memo.TerrainMaterials.TryGetValue(terrainInstance, out var terrainMtrlCache))
                {
                    terrainMtrlCache = new Dictionary<string, MaterialBuilder>();
                    ctx.Memo.TerrainMaterials[terrainInstance] = terrainMtrlCache;
                }
                
                if (terrainMtrlCache.TryGetValue(mtrlPath, out var cachedBuilder))
                {
                    materialBuilders.Add(cachedBuilder);
                }
                else
                {
                    var materialBuilder = MaterialComposeUtil.ComposeMaterial(ctx, mtrlPath);
                    materialBuilders.Add(materialBuilder);
                }
            }

            var model = new Model(mdlPath, mdlFile, null);
            var meshes = ModelBuilder.BuildMeshes(model, materialBuilders, [], null, ctx.Config.CreateMeshBuilderOptions());

            var plateRoot = new NodeBuilder(mdlPath);
            for (var meshIdx = 0; meshIdx < meshes.Count; meshIdx++)
            {
                if (ctx.CancellationToken.IsCancellationRequested) break;
                var mesh = meshes[meshIdx];
                scene.AddRigidMesh(mesh.Mesh, plateRoot);
            }

            plateRoot.SetLocalTransform(plateTransform.AffineTransform, true);
            root.AddNode(plateRoot);
            terrainProgress.IncrementProgress();
        }
        
        terrainProgress.IsComplete = true;

        if (ctx.Config.IncludeGrass || ctx.Config.IncludeGrassBlades)
        {
            ComposeGrass(ctx, terrainInstance, rootProgress);
        }

        root.SetLocalTransform(terrainInstance.Transform.AffineTransform, true);
        return root;
    }

    private sealed class GrassContext
    {
        public required GzdFile Gzd { get; init; }
        public required string GrassDir { get; init; }
        public SceneBuilder? ModelScene { get; init; }
        public SceneBuilder? BladeScene { get; init; }
        public MaterialBuilder BladeMaterial { get; } = new("grass_blades");
        public MeshBuilder<VertexPosition, GrassBladeVertex, VertexEmpty>?[] BladeMeshes { get; } = new MeshBuilder<VertexPosition, GrassBladeVertex, VertexEmpty>?[3];
        public Dictionary<int, IMeshBuilder<MaterialBuilder>[]?> SlotMeshCache { get; } = new();
        public int ModelCount;
        public int BladeCount;
    }

    private static void ComposeGrass(ExportContext ctx, ParsedTerrainInstance terrainInstance, ExportProgress rootProgress)
    {
        var grassDir = $"{terrainInstance.Path.GamePath}/grass";
        var gzdData = ctx.Pack.GetFileOrReadFromDisk($"{grassDir}/grass_zone_data.gzd");
        if (gzdData == null) return;

        GzdFile gzd;
        try
        {
            gzd = new GzdFile(gzdData);
        }
        catch (Exception e)
        {
            ctx.Logger.LogWarning("Failed to parse {GrassDir}/grass_zone_data.gzd: {Message}", grassDir, e.Message);
            return;
        }

        var composeModels = ctx.Config.IncludeGrass;
        var composeBlades = ctx.Config.IncludeGrassBlades;
        int[] tiers = composeBlades ? [0, 1, 2] : [2];
        var grassProgress = new ExportProgress(tiers.Sum(t => gzd.Cells[t].Length), "Grass Cells");
        rootProgress.Children.Add(grassProgress);

        var grass = new GrassContext
        {
            Gzd = gzd,
            GrassDir = grassDir,
            ModelScene = composeModels ? new SceneBuilder() : null,
            BladeScene = composeBlades ? new SceneBuilder() : null,
        };

        foreach (var (tier, cell) in tiers.SelectMany(t => gzd.Cells[t].Select(c => (t, c))))
        {
            if (ctx.CancellationToken.IsCancellationRequested) break;
            if (ctx.Config.LimitTerrainExportRange)
            {
                var distance = Vector2.Distance(
                    new Vector2(terrainInstance.SearchOrigin.X, terrainInstance.SearchOrigin.Z),
                    new Vector2(cell.Center.X, cell.Center.Z));
                if (distance - cell.Radius > ctx.Config.TerrainExportDistance)
                {
                    grassProgress.IncrementProgress();
                    continue;
                }
            }

            var ggdPath = $"{grassDir}/{cell.GgdName}";
            var ggdData = ctx.Pack.GetFileOrReadFromDisk(ggdPath);
            if (ggdData == null)
            {
                ctx.Logger.LogWarning("Failed to load grass cell {GgdPath}", ggdPath);
                grassProgress.IncrementProgress();
                continue;
            }

            GgdFile ggd;
            try
            {
                ggd = new GgdFile(ggdData);
            }
            catch (Exception e)
            {
                ctx.Logger.LogWarning("Failed to parse {GgdPath}: {Message}", ggdPath, e.Message);
                grassProgress.IncrementProgress();
                continue;
            }

            for (var recordIdx = 0; recordIdx < ggd.Records.Length; recordIdx++)
            {
                var record = ggd.Records[recordIdx];
                // instance stream order: blade LOD0/1/2 groups first, then model slots 0..31
                int streamIdx;
                if (composeBlades)
                {
                    streamIdx = AppendGrassBladeInstances(grass, ggd, record, tier);
                }
                else
                {
                    // skip lod streams if not in use
                    streamIdx = record.Header.LodCount(0) + record.Header.LodCount(1) + record.Header.LodCount(2);
                }

                if (composeModels)
                {
                    ComposeGrassModelInstances(ctx, grass, ggd, record, cell, recordIdx, streamIdx);
                }
            }

            grassProgress.IncrementProgress();
        }

        if (composeBlades)
        {
            AddGrassBladeNodes(ctx, grass);
        }

        grassProgress.IsComplete = true;
        if (grass.ModelCount == 0 && grass.BladeCount == 0) return;

        var baseName = terrainInstance.Path.GamePath;
        if (grass.ModelScene != null && grass.ModelCount > 0)
        {
            SaveScene(ctx, grass.ModelScene, $"{baseName}_grass_models");
        }

        if (grass.BladeScene != null && grass.BladeCount > 0)
        {
            SaveScene(ctx, grass.BladeScene, $"{baseName}_grass_blades");
        }

        ctx.Logger.LogInformation("Composed {ModelCount} grass model instances and {BladeCount} blade points from {GrassDir}",
                                  grass.ModelCount, grass.BladeCount, grassDir);
    }

    private static int AppendGrassBladeInstances(GrassContext grass, GgdFile ggd, GgdRecord record, int tier)
    {
        var mesh = grass.BladeMeshes[tier] ??=
            new MeshBuilder<VertexPosition, GrassBladeVertex, VertexEmpty>($"grass_blades_{"hml"[tier]}");
        var primitive = mesh.UsePrimitive(grass.BladeMaterial, 1);
        var streamIdx = 0;
        for (var lodGroup = 0; lodGroup < 3; lodGroup++)
        {
            for (var k = 0; k < record.Header.LodCount(lodGroup); k++, streamIdx++)
            {
                var instance = record.Instances[streamIdx];
                primitive.AddPoint(BuildBladeVertex(ggd, instance, lodGroup));
                grass.BladeCount++;
            }
        }

        return streamIdx;
    }

    private static void ComposeGrassModelInstances(
        ExportContext ctx,
        GrassContext grass, GgdFile ggd, GgdRecord record, GzdCell cell, int recordIdx, int streamIdx)
    {
        for (var slot = 0; slot < 32; slot++)
        {
            var count = record.Header.ModelCount(slot);
            if (count == 0) continue;

            var meshes = ComposeGrassModelSlot(ctx, grass, slot);
            if (meshes == null)
            {
                streamIdx += count;
                continue;
            }

            for (var k = 0; k < count; k++, streamIdx++)
            {
                var instance = record.Instances[streamIdx];
                var position = ggd.Header.BasePosition + new Vector3(
                    (float)instance.Position.X, (float)instance.Position.Y, (float)instance.Position.Z);
                var rotation = Quaternion.Normalize(new Quaternion(
                    (float)instance.RotX, (float)instance.RotY, (float)instance.RotZ, (float)instance.RotW));
                // ScaleA = x/z, ScaleB = y; ScaleMul is a /255 uniform multiplier
                var scale = new Vector3((float)instance.ScaleA, (float)instance.ScaleB, (float)instance.ScaleA) * (instance.ScaleMul / 255f);
                var transform = new Transform(position, rotation, scale);

                var node = new NodeBuilder($"Grass_{cell.GgdName}_r{recordIdx}_s{slot}_{k}")
                {
                    Extras = JsonNode.Parse(JsonSerializer.Serialize(new
                    {
                        ModelPath = grass.Gzd.ModelPaths[slot],
                        GrassCell = cell.GgdName,
                        GrassModelSlot = slot,
                    }, ExportContext.JsonOptions))
                };
                foreach (var mesh in meshes)
                {
                    grass.ModelScene!.AddRigidMesh(mesh, node);
                }

                node.SetLocalTransform(transform.AffineTransform, false);
                grass.ModelCount++;
            }
        }
    }

    private static void AddGrassBladeNodes(ExportContext ctx, GrassContext grass)
    {
        if (grass.BladeMeshes.All(m => m == null)) return;

        var grassTextures = grass.Gzd.TextureSuffixes
                               .Where(s => !string.IsNullOrEmpty(s))
                               .Select(s => $"{grass.GrassDir}/{s}.tex")
                               .Select(object (texPath) =>
                               {
                                   try
                                   {
                                       var cachePath = Path.GetRelativePath(ctx.CacheDir, ctx.Assets.CacheTexture(texPath));
                                       return new { GamePath = texPath, CachePath = (string?)cachePath };
                                   }
                                   catch (Exception e)
                                   {
                                       ctx.Logger.LogWarning("Failed to cache grass texture {TexPath}: {Message}", texPath, e.Message);
                                       return new { GamePath = texPath, CachePath = (string?)null };
                                   }
                               })
                               .ToArray();

        for (var tier = 0; tier < 3; tier++)
        {
            if (grass.BladeMeshes[tier] == null) continue;

            var node = new NodeBuilder($"GrassBlades_{grass.GrassDir}_{"hml"[tier]}")
            {
                Extras = JsonNode.Parse(JsonSerializer.Serialize(new
                {
                    GrassBladeTier = $"{"hml"[tier]}",
                    GrassTextures = grassTextures,
                    Attributes = new
                    {
                        COLOR_0 = "colorR, colorG, 0, 1",
                        _ROTATION = "instance quaternion x, y, z, w",
                        _SCALE = "scaleA (x/z), scaleB (y), scaleMul, unused",
                        _INFO = "blade type 0-7, blade LOD group 0-2, flags, param",
                        _BEND = "per-type bend amount, bend scale",
                        _RANDRANGE = "cell header scaleMin, scaleMax, rotMin, rotMax (radians)",
                    },
                }, ExportContext.JsonOptions))
            };
            grass.BladeScene!.AddRigidMesh(grass.BladeMeshes[tier]!, node);
        }
    }

    private static VertexBuilder<VertexPosition, GrassBladeVertex, VertexEmpty> BuildBladeVertex(
        GgdFile ggd, GgdInstance instance, int lodGroup)
    {
        var position = ggd.Header.BasePosition + new Vector3(
            (float)instance.Position.X, (float)instance.Position.Y, (float)instance.Position.Z);

        var vertex = new GrassBladeVertex
        {
            Color = new Vector4((float)instance.ColorR, (float)instance.ColorG, 0, 1),
            Rotation = new Vector4((float)instance.RotX, (float)instance.RotY, (float)instance.RotZ, (float)instance.RotW),
            Scale = new Vector4((float)instance.ScaleA, (float)instance.ScaleB, instance.ScaleMul / 255f, 0),
            Info = new Vector4(instance.TypeIndex, lodGroup, instance.Flags, instance.Param / 255f),
            Bend = new Vector2(ggd.BendParams[instance.TypeIndex] / 255f, (ggd.ScaleParams[instance.TypeIndex] / 255f * 0.5f) + 1f),
            RandRange = new Vector4((float)ggd.Header.ScaleMin.X, (float)ggd.Header.ScaleMax.X, (float)ggd.Header.RotMin.X, (float)ggd.Header.RotMax.X),
        };
        return new VertexBuilder<VertexPosition, GrassBladeVertex, VertexEmpty>(new VertexPosition(position), vertex);
    }

    private static IMeshBuilder<MaterialBuilder>[]? ComposeGrassModelSlot(ExportContext ctx, GrassContext grass, int slot)
    {
        if (grass.SlotMeshCache.TryGetValue(slot, out var cached)) return cached;

        IMeshBuilder<MaterialBuilder>[]? meshes = null;
        if (slot >= grass.Gzd.ModelPaths.Length)
        {
            ctx.Logger.LogWarning("Grass model slot {Slot} out of range ({Count} model paths in gzd)", slot, grass.Gzd.ModelPaths.Length);
        }
        else
        {
            var mdlPath = grass.Gzd.ModelPaths[slot];
            var mdlData = ctx.Pack.GetFileOrReadFromDisk(mdlPath);
            if (mdlData == null)
            {
                ctx.Logger.LogWarning("Failed to load grass model {MdlPath}", mdlPath);
            }
            else
            {
                var mdlFile = new MdlFile(mdlData);
                var materialBuilders = mdlFile.GetMaterialNames()
                                              .Select(x => MaterialComposeUtil.ComposeMaterial(ctx, x.Value))
                                              .ToList();
                var model = new Model(mdlPath, mdlFile, null);
                meshes = ModelBuilder.BuildMeshes(model, materialBuilders, [], null, ctx.Config.CreateMeshBuilderOptions())
                                     .Select(x => x.Mesh).ToArray();
            }
        }

        grass.SlotMeshCache[slot] = meshes;
        return meshes;
    }

    public static NodeBuilder ComposeEnvLight(ExportContext ctx, ParsedEnvLightInstance instance, SceneBuilder sceneBuilder)
    {
        var root = new NodeBuilder($"{instance.Type}_{instance.Id}");
        var lt = instance.Lighting;
        var lights = new List<(Vector3, Vector3, float, string)>
        {
            (lt.SunLightColor.Rgb, lt.SunLightColor._vec3, lt.SunLightColor.HdrIntensity, "SunLight"),
            (lt.MoonLightColor.Rgb, lt.SunLightColor._vec3, lt.MoonLightColor.HdrIntensity, "MoonLight"),
            (lt.Ambient.Rgb, lt.SunLightColor._vec3, lt.Ambient.HdrIntensity, "AmbientLight")
        };
        var transform = instance.Transform with {Rotation = Quaternion.Identity};
        
        foreach (var (color, rawColor, intensity, name) in lights)
        {
            var lightRoot = new NodeBuilder($"Light_{instance.Type}_{name}_{instance.Id}");
            var lightBuilder = new LightBuilder.Point
            {
                Color = color,
                Intensity = intensity,
                Name = lightRoot.Name
            };
            
            var extras = new Dictionary<string, object>
            {
                { "ColorHDR", rawColor },
                { "ColorRGB", color },
                { "HDRIntensity", intensity },
                { "LightType", name },
            };
            lightBuilder.Extras = JsonNode.Parse(JsonSerializer.Serialize(extras, ExportContext.JsonOptions));
            lightRoot.Extras = JsonNode.Parse(JsonSerializer.Serialize(extras, ExportContext.JsonOptions));
            
            sceneBuilder.AddLight(lightBuilder, lightRoot);
            lightRoot.SetLocalTransform(transform.AffineTransform, true);
            root.AddNode(lightRoot);
        }

        return root;
    }
    
    public static NodeBuilder? ComposeLight(ExportContext ctx, ParsedLightInstance instance, SceneBuilder scene)
    {
        if (instance.Light.Range <= 0)
        {
            return null;
        }
        
        var root = new NodeBuilder();
        var transform = instance.Transform;
        
        // idk if its blender, sharpgltf or game engine stuff but flip the rotation for lights (only tested spot though)
        var rotation = transform.Rotation;
        rotation *= Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI);
                
        transform = transform with {Rotation = rotation};
        var light = instance.Light;
        
        root.Name = $"Light_{instance.Type}_{light.LightType}_{instance.Id}";
        
        LightBuilder? lightBuilder;
        switch (light.LightType)
        {
            case LightType.Directional:
                lightBuilder = new LightBuilder.Directional
                {
                    Color = light.Color.Rgb,
                    Intensity = light.Color.HdrIntensity,
                    Name = root.Name,
                };
                break;
            case LightType.PointLight:
            // TODO: Capsule and area dont belong here but there isn't a gltf equivalent
            case LightType.CapsuleLight:
            case LightType.AreaLight:
                lightBuilder = new LightBuilder.Point
                {
                    Color = light.Color.Rgb,
                    Intensity = light.Color.HdrIntensity,
                    Range = light.Range,
                    Name = root.Name
                };
                break;
            case LightType.SpotLight:
                var (outerConeAngle, innerConeAngle) = FixSpotLightAngles(
                    DegreesToRadians(light.LightAngle + light.FalloffAngle), 
                    DegreesToRadians(light.LightAngle));
                
                lightBuilder = new LightBuilder.Spot
                {
                    Color = light.Color.Rgb,
                    Intensity = light.Color.HdrIntensity,
                    Range = light.Range,
                    InnerConeAngle = innerConeAngle,
                    OuterConeAngle = outerConeAngle,
                    Name = root.Name
                };
                break;
            default:
                ctx.Logger.LogWarning("Unsupported light type: {LightType}", light.LightType);
                return null;
        }

        var extras = new Dictionary<string, object>()
        {
            { "LightType", light.LightType.ToString() },
            { "Range", light.Range },
            { "FalloffType", light.FalloffType.ToString() },
            { "Falloff", light.Falloff },
            { "ShadowFar", light.ShadowFar },
            { "ShadowNear", light.ShadowNear },
            { "CharaShadowRange", light.CharaShadowRange },
            { "LightAngle", light.LightAngle },
            { "FalloffAngle", light.FalloffAngle },
            { "AreaAngle", light.AreaAngle },
            { "ColorHDR", light.Color._vec3 },
            { "ColorRGB", light.Color.Rgb },
            { "Intensity", light.Color.Intensity },
            { "HDRIntensity", light.Color.HdrIntensity },
            { "BoundsMin", light.Bounds.Min },
            { "BoundsMax", light.Bounds.Max },
            { "Flags", light.Flags },
        };

        foreach (var lightFlag in Enum.GetValues<LightFlags>())
        {
            extras.Add(lightFlag.ToString(), light.Flags.HasFlag(lightFlag));
        }
        
        // doesn't appear to set extras on the light itself
        lightBuilder.Extras = JsonNode.Parse(JsonSerializer.Serialize(extras, ExportContext.JsonOptions));
        
        root.Extras = JsonNode.Parse(JsonSerializer.Serialize(extras, ExportContext.JsonOptions));
        
        scene.AddLight(lightBuilder, root);
        root.SetLocalTransform(transform.AffineTransform, true);
        
        return root;

        float DegreesToRadians(float degrees)
        {
            return degrees * (MathF.PI / 180f);
        }
        
        (float outer, float inner) FixSpotLightAngles(float outerConeAngle, float innerConeAngle)
        {                    
            // inner must be less than or equal to outer
            // outer (due to blender bug and sharpgltf removing if the value is equal to the default) needs to be greater than inner and not equal to pi / 4
            // TODO: https://github.com/KhronosGroup/glTF-Blender-IO/issues/2349
            if (innerConeAngle > outerConeAngle)
            {
                throw new Exception("Inner cone angle must be less than or equal to outer cone angle");
            }
        
            if (MathF.Abs(outerConeAngle - (MathF.PI / 4f)) < 0.0001f)
            {
                outerConeAngle = (MathF.PI / 4f) - 0.0001f;
            }
        
            outerConeAngle = Math.Clamp(outerConeAngle, 0.0002f, (MathF.PI / 2f) - 0.0001f);
            innerConeAngle = Math.Clamp(innerConeAngle, 0.0001f, outerConeAngle  - 0.0001f);
        
            return (outerConeAngle, innerConeAngle);
        }
    }
}

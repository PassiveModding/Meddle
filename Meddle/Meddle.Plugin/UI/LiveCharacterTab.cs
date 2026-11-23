using System.Diagnostics;
using System.Text.Json;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Common.Math;
using FFXIVClientStructs.Interop;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using Meddle.Formats.Constants;
using Meddle.Formats.Files;
using Meddle.Formats.Helpers;
using Meddle.Plugin.Models;
using Meddle.Plugin.Models.Composer;
using Meddle.Plugin.Models.Layout;
using Meddle.Plugin.Models.Structs;
using Meddle.Plugin.Services;
using Meddle.Plugin.UI.Layout;
using Meddle.Plugin.UI.Windows;
using Meddle.Plugin.Utils;
using Meddle.Utils;
using Meddle.Utils.Export;
using Meddle.Utils.Helpers;
using Microsoft.Extensions.Logging;
using SharpGLTF.Scenes;
using SkiaSharp;
using CSCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using CSCharacterBase = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase;
using CSMaterial = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Material;
using CSModel = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Model;

namespace Meddle.Plugin.UI;

public unsafe class LiveCharacterTab : ITab
{
    private readonly CommonUi commonUi;
    private readonly SigUtil sigUtil;
    private readonly Configuration config;
    private readonly MdlMaterialWindowManager mdlMaterialWindowManager;
    private readonly ComposerFactory composerFactory;
    public MenuType MenuType => MenuType.Default;

    private readonly FileDialogManager fileDialog = new()
    {
        AddedWindowFlags = ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking
    };

    private readonly ILogger<LiveCharacterTab> log;
    private readonly SqPack.SqPack pack;
    private readonly PbdHooks pbd;
    private readonly Dictionary<nint, bool> selectedModels = new();
    private readonly TextureCache textureCache;
    private readonly ResolverService resolverService;
    private readonly StainProvider stainProvider;
    private readonly ITextureProvider textureProvider;
    private Task exportTask = Task.CompletedTask;
    private CancellationTokenSource cancelToken = new();

    private ICharacter? selectedCharacter;
    private ProgressWrapper? progress;
    private bool requestedPopup;
    private Action? drawExportSettingsCallback;

    public LiveCharacterTab(
        ILogger<LiveCharacterTab> log,
        ITextureProvider textureProvider,
        TextureCache textureCache,
        ResolverService resolverService,
        StainProvider stainProvider,
        SqPack.SqPack pack,
        PbdHooks pbd,
        CommonUi commonUi,
        SigUtil sigUtil,
        Configuration config,
        MdlMaterialWindowManager mdlMaterialWindowManager,
        ComposerFactory composerFactory)
    {
        this.log = log;
        this.textureProvider = textureProvider;
        this.textureCache = textureCache;
        this.resolverService = resolverService;
        this.stainProvider = stainProvider;
        this.pack = pack;
        this.pbd = pbd;
        this.commonUi = commonUi;
        this.sigUtil = sigUtil;
        this.config = config;
        this.mdlMaterialWindowManager = mdlMaterialWindowManager;
        this.composerFactory = composerFactory;
    }

    private bool IsDisposed { get; set; }

    public string Name => "Character";
    public int Order => (int)WindowOrder.Character;

    public void Draw()
    {
        UiUtil.DrawProgress(exportTask, progress, cancelToken);
        commonUi.DrawCharacterSelect(ref selectedCharacter, CharacterValidationFlags.IsVisible);
        if (selectedCharacter != null)
        {
            var charPtr = (CSCharacter*)selectedCharacter.Address;
            DrawCharacter(charPtr, "Character");
        }
        else
        {
            ImGui.Text("No character selected");
        }

        fileDialog.Draw();
        if (requestedPopup)
        {
            ImGui.OpenPopup("ExportSettingsPopup");
            requestedPopup = false;
        }

        if (drawExportSettingsCallback != null)
        {
            drawExportSettingsCallback();
        }
    }

    public void Dispose()
    {
        if (!IsDisposed)
        {
            log.LogDebug("Disposing CharacterTabAlt");
            selectedModels.Clear();
            IsDisposed = true;
        }
    }

    private void DrawCharacter(CSCharacter* character, string name, int depth = 0)
    {
        var sw = Stopwatch.StartNew();
        if (depth > 3)
        {
            ImGui.Text("Bad things happened, too deep");
            return;
        }

        if (character == null)
        {
            ImGui.Text("Character is null");
            return;
        }

        var drawObject = character->GameObject.DrawObject;
        ImGui.Text(name);
        if (drawObject == null)
        {
            ImGui.Text("Draw object is null");
            return;
        }
        if (drawObject->GetObjectType() != ObjectType.CharacterBase)
        {
            ImGui.Text("Draw object is not a character base");
            return;
        }

        var cBase = (CSCharacterBase*)drawObject;
        var modelType = cBase->GetModelType();
        if (modelType == CSCharacterBase.ModelType.Human)
        {
            //humanData = resolverService.ParseHuman(cBase);
            var humanData = ParseMaterialUtil.ParseHuman(cBase);
            DrawHumanCharacter(humanData);
            ExportButton("Export All Models With Attaches", () =>
            {
                var info = resolverService.ParseCharacter(character);
                if (info == null)
                {
                    throw new Exception("Failed to get character info from draw object");
                }

                return info;
            }, character->NameString.GetCharacterName(config, character->ObjectKind));

            ImGui.SameLine();
            UiUtil.HintCircle("Attaches are weapons, mounts, companions, parasols, etc. If you wish to export them separately, use the export buttons in their respective sections.");
        }

        DrawDrawObject(drawObject, character->NameString.GetCharacterName(config, character->ObjectKind));

        try
        {
            for (var weaponIdx = 0; weaponIdx < character->DrawData.WeaponData.Length; weaponIdx++)
            {
                var weaponData = character->DrawData.WeaponData[weaponIdx];
                if (weaponData.DrawData.DrawObject != null)
                {
                    ImGui.Separator();
                    ImGui.Text($"Weapon {weaponIdx}");
                    DrawDrawObject(weaponData.DrawData.DrawObject, $"{character->NameString.GetCharacterName(config, character->ObjectKind)}_Weapon");
                }
            }

            if (character->Mount.MountObject != null)
            {
                ImGui.Separator();
                DrawCharacter(character->Mount.MountObject, "Mount", depth + 1);
            }

            // if (character->CompanionData.CompanionObject != null)
            // {
            //     ImGui.Separator();
            //     DrawCharacter(&character->CompanionData.CompanionObject->Character, "Companion", depth + 1);
            // }

            if (character->OrnamentData.OrnamentObject != null)
            {
                ImGui.Separator();
                DrawCharacter(&character->OrnamentData.OrnamentObject->Character, "Ornament", depth + 1);
            }
        }
        catch (Exception ex)
        {
            ImGui.Text($"Error: {ex.Message}");
        }

        if (depth == 0)
        {
            try
            {
                DrawLinkedAttaches(character, character->NameString.GetCharacterName(config, character->ObjectKind));  
            }
            catch (Exception ex)
            {
                ImGui.Text($"Error: {ex.Message}");
            }
        }

        sw.Stop();
        if (config.DisplayDebugInfo && depth == 0)
        {
            ImGui.Text($"Character draw time: {sw.ElapsedMilliseconds} ms");
        }
    }
    
    private void DrawLinkedAttaches(CSCharacter* character, string name)
    {
        List<Pointer<CSCharacterBase>> linked;
        try
        {
            linked = StructExtensions.GetLinkedAttaches(character, sigUtil);
        }
        catch (Exception ex)
        {
            ImGui.Text($"Failed to resolve Attach vtable: {ex.Message}");
            return;
        }

        if (linked.Count == 0)
        {
            ImGui.TextDisabled("No additional linked attaches found outside Weapon/Mount/Ornament.");
            return;
        }

        for (var linkedIdx = 0; linkedIdx < linked.Count; linkedIdx++)
        {
            var childCBase = linked[linkedIdx].Value;
            if (childCBase == null)
                continue;

            using var linkedId = ImRaii.PushId($"LinkedAttach_{(nint)childCBase}");
            ImGui.Separator();
            ImGui.Text($"Linked Attach #{linkedIdx} (CharacterBase 0x{(nint)childCBase:X8})");
            DrawDrawObject((DrawObject*)childCBase, $"{name}_LinkedAttach{linkedIdx}");
        }
    }

    private void ExportButton(string text, Func<ParsedCharacterInfo> resolve, string name)
    {
        using var disabled = ImRaii.Disabled(!exportTask.IsCompleted);
        if (ImGui.Button(text))
        {
            requestedPopup = true;
            var parsedCharacterInfo = resolve();
            var configClone = config.ExportConfig.Clone();
            configClone.SetDefaultCloneOptions();
            drawExportSettingsCallback = () => DrawExportSettings(parsedCharacterInfo, name, configClone);
        }
    }

    private void ExportMenuItem(string text, Func<ParsedCharacterInfo> resolve, string name)
    {
        if (ImGui.MenuItem(text))
        {
            requestedPopup = true;
            var parsedCharacterInfo = resolve();
            var configClone = config.ExportConfig.Clone();
            configClone.SetDefaultCloneOptions();
            drawExportSettingsCallback = () => DrawExportSettings(parsedCharacterInfo, name, configClone);
        }
    }

    private void DrawExportSettings(ParsedCharacterInfo characterInfo, string name, Configuration.ExportConfiguration exportConfig)
    {
        if (!exportTask.IsCompleted)
        {
            log.LogWarning("Export task already running");
            return;
        }

        if (!ImGui.BeginPopup("ExportSettingsPopup", ImGuiWindowFlags.AlwaysAutoResize)) return;
        try
        {
            var exportFlags = UiUtil.ExportConfigDrawFlags.ShowExportPose |
                              UiUtil.ExportConfigDrawFlags.ShowSubmeshOptions;
            if (characterInfo.Models.Count == 1)
            {
                exportFlags |= UiUtil.ExportConfigDrawFlags.ShowUseDeformer;
            }

            if (characterInfo.Attaches.Count > 0)
            {
                exportFlags |= UiUtil.ExportConfigDrawFlags.ShowAttachOptions;
            }

            if (UiUtil.DrawExportConfig(exportConfig, exportFlags))
            {
                config.ExportConfig.Apply(exportConfig);
                config.Save();
            }

            if (ImGui.Button("Export"))
            {
                name = name.SanitizeFileName();
                var defaultName = $"Character-{name}-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}";
                cancelToken = new CancellationTokenSource();
                fileDialog.SaveFolderDialog("Save Instances", defaultName,
                                            (result, path) =>
                                            {
                                                if (!result) return;
                                                exportTask = Task.Run(() =>
                                                {
                                                    string[] context = [$"Character: {name}", $"Models: {characterInfo.Models.Count}"];
                                                    ExportLogSession.Run(path, exportConfig, context, cancelToken.Token, () =>
                                                    {
                                                        Directory.CreateDirectory(path);
                                                        var characterBlob = JsonSerializer.Serialize(characterInfo, MaterialComposer.JsonOptions);
                                                        File.WriteAllText(Path.Combine(path, $"{name}_blob.json"), characterBlob);
                                                        var composer = composerFactory.CreateCharacterComposer(path, exportConfig, cancelToken.Token);
                                                        var scene = new SceneBuilder();
                                                        var characterRoot = new NodeBuilder($"Character-{name}");
                                                        scene.AddNode(characterRoot);
                                                        progress = new ProgressWrapper
                                                        {
                                                            Progress = new ExportProgress(characterInfo.Models.Count, "Character")
                                                        };
                                                        composer.Compose(characterInfo, scene, characterRoot, progress.Progress);
                                                        var modelRoot = scene.ToGltf2();
                                                        ExportUtil.SaveAsType(modelRoot, exportConfig.ExportType, path, name);
                                                    });
                                                    ExportUtil.OpenExportFolderInExplorer(path, config, cancelToken.Token);
                                                });
                                            }, config.ExportDirectory);

                drawExportSettingsCallback = null;
                ImGui.CloseCurrentPopup();
            }

            ImGui.SameLine();
            if (ImGui.Button("Cancel"))
            {
                drawExportSettingsCallback = null;
                ImGui.CloseCurrentPopup();
            }
        } finally
        {
            ImGui.EndPopup();
        }
    }

    private void DrawDrawObject(DrawObject* drawObject, string name)
    {
        if (drawObject == null)
        {
            ImGui.Text("Draw object is null");
            return;
        }

        var objectType = drawObject->Object.GetObjectType();
        if (objectType != ObjectType.CharacterBase)
        {
            ImGui.Text($"Draw object is not a character base ({objectType})");
            return;
        }

        using var drawObjectId = ImRaii.PushId($"{(nint)drawObject}");
        var cBase = (CSCharacterBase*)drawObject;

        ExportButton("Export All Models", () =>
        {
            var info = resolverService.ParseDrawObject((DrawObject*)cBase);
            if (info == null)
            {
                throw new Exception("Failed to get character info from draw object");
            }

            return info;
        }, name);

        ImGui.SameLine();
        var currentSelectedModels = cBase->ModelsSpan.ToArray().Where(modelPtr =>
        {
            if (modelPtr == null) return false;
            return selectedModels.ContainsKey((nint)modelPtr.Value) && selectedModels[(nint)modelPtr.Value];
        }).ToArray();
        using (ImRaii.Disabled(currentSelectedModels.Length == 0))
        {
            var label = $"Export Selected Models ({currentSelectedModels.Length})";
            ExportButton(label, () =>
            {
                var info = resolverService.ParseDrawObject((DrawObject*)cBase);
                if (info == null)
                {
                    throw new Exception("Failed to get character info from draw object");
                }

                // filter out only selected models
                return info with
                {
                    Models = info.Models.Where(x => currentSelectedModels.Any(m => (nint)m.Value == x.ModelAddress)).ToArray(),
                    Attaches = []
                };
            }, name);
        }

        using var modelTable = ImRaii.Table("##Models", 2, ImGuiTableFlags.Borders | ImGuiTableFlags.Resizable);
        ImGui.TableSetupColumn("Options", ImGuiTableColumnFlags.WidthFixed, 80);
        ImGui.TableSetupColumn("Character Data", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();

        foreach (var modelPtr in cBase->ModelsSpan)
        {
            if (modelPtr == null)
            {
                continue;
            }

            DrawModel(cBase, modelPtr.Value);
        }
    }

    private void DrawModel(Pointer<CharacterBase> cPtr, Pointer<CSModel> mPtr)
    {
        if (cPtr == null || cPtr.Value == null)
        {
            return;
        }

        if (mPtr == null || mPtr.Value == null || mPtr.Value->ModelResourceHandle == null)
        {
            return;
        }

        var cBase = cPtr.Value;
        var model = mPtr.Value;
        var modelType = cBase->GetModelType();
        using var modelId = ImRaii.PushId($"{(nint)model}");
        ImGui.TableNextRow();
        var fileName = model->ModelResourceHandle->FileName.ParseString();
        var modelName = cBase->ResolveMdlPath(model->SlotIndex);

        ImGui.TableSetColumnIndex(0);
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            if (ImGui.Button(FontAwesomeIcon.FileExport.ToIconString()))
            {
                ImGui.OpenPopup("ExportModelPopup");
            }

            ImGui.SameLine();
            var selected = selectedModels.ContainsKey((nint)model);
            if (ImGui.Checkbox("##Selected", ref selected))
            {
                if (selected)
                {
                    selectedModels[(nint)model] = true;
                }
                else
                {
                    selectedModels.Remove((nint)model);
                }
            }
        }

        // popup for export options
        if (ImGui.BeginPopupContextItem("ExportModelPopup"))
        {
            var defaultFileName = Path.GetFileName(fileName);

            if (ImGui.MenuItem("Export as mdl"))
            {
                fileDialog.SaveFileDialog("Save Model", "Model File{.mdl}", defaultFileName, ".mdl",
                                          (result, path) =>
                                          {
                                              if (!result) return;
                                              var data = pack.GetFileOrReadFromDisk(fileName);
                                              if (data == null)
                                              {
                                                  log.LogError(
                                                      "Failed to get model data from pack or disk for {FileName}",
                                                      fileName);
                                                  return;
                                              }

                                              File.WriteAllBytes(path, data);
                                          }, config.ExportDirectory);
            }

            ExportMenuItem("Export as gLTF", () =>
                           {
                               var info = resolverService.ParseDrawObject((DrawObject*)cBase);
                               if (info == null)
                               {
                                   throw new Exception("Failed to get character info from draw object");
                               }

                               return info with {Models = info.Models.Where(x => x.ModelAddress == (nint)model).ToArray(), Attaches = []};
                           }, $"{defaultFileName}");
            
            
            if (config.DisplayDebugInfo)
            {
                // Note; since character materials are stored in model->Materials instead of model->ModelResourceHandle->Materials, 
                if (ImGui.MenuItem("Open Material Window"))
                {
                    mdlMaterialWindowManager.AddMaterialWindow(model);
                }
            }

            ImGui.EndPopup();
        }

        ImGui.TableSetColumnIndex(1);

        var header = $"[{model->SlotIndex}]";
        if (modelType == CSCharacterBase.ModelType.Human && Enum.IsDefined((HumanModelSlotIndex)model->SlotIndex))
        {
            header += $"[{(HumanModelSlotIndex)model->SlotIndex}]";
        }
        header += $" {modelName}";
        bool modelEnabled = ((MeddleModel*)model)->BodyVisible;
        if (!modelEnabled)
        {
            header += " (Hidden)";
        }
        if (ImGui.CollapsingHeader(header))
        {
            UiUtil.Text($"Game File Name: {modelName}", modelName);
            UiUtil.Text($"File Name: {fileName}", fileName);
            ImGui.Text($"Slot Index: {model->SlotIndex}");
            if (modelType == CharacterBase.ModelType.Human)
            {
                var equipmentModelId = ParseMaterialUtil.GetEquipmentModelId(cBase, (HumanEquipmentSlotIndex)model->SlotIndex);
                if (equipmentModelId != null)
                {
                    ImGui.Text($"Equipment Model Id: {equipmentModelId.Value.Id}");
                    ImGui.Text($"Equipment Model Variant: {equipmentModelId.Value.Variant}");
                }
                var stain0 = equipmentModelId != null ? StainProvider.GetStain(equipmentModelId.Value.Stain0) : null;
                var stain1 = equipmentModelId != null ? StainProvider.GetStain(equipmentModelId.Value.Stain1) : null;
                if (stain0 != null)
                {
                    ImGui.Text($"Stain 0: {stain0.Value.Name.ExtractText()} ({stain0.Value.RowId})");
                    ImGui.SameLine();
                    ImGui.ColorButton("##Stain0", StainProvider.GetStainColor(stain0.Value));
                }

                if (stain1 != null)
                {
                    ImGui.Text($"Stain 1: {stain1.Value.Name.ExtractText()} ({stain1.Value.RowId})");
                    ImGui.SameLine();
                    ImGui.ColorButton("##Stain1", StainProvider.GetStainColor(stain1.Value));
                }
            }

            UiUtil.Text($"Skeleton Ptr: {(nint)model->Skeleton:X8}", $"{(nint)model->Skeleton:X8}");
            var deformerInfo = modelType == CharacterBase.ModelType.Human ? pbd.TryGetDeformer((nint)cBase, model->SlotIndex) : null;
            if (deformerInfo != null)
            {
                ImGui.Text(
                    $"Deformer Id: {(GenderRace)deformerInfo.Value.DeformerId} ({deformerInfo.Value.DeformerId})");
                ImGui.Text($"RaceSex Id: {(GenderRace)deformerInfo.Value.RaceSexId} ({deformerInfo.Value.RaceSexId})");
                ImGui.Text($"Pbd Path: {deformerInfo.Value.PbdPath}");
            }
            else
            {
                ImGui.Text("No deformer info found");
            }
            ImGui.Text($"Model Enabled: {modelEnabled}");
            
            var modelShapeAttributes = StructExtensions.ParseModelShapeAttributes(model);
            DrawShapeAttributeTable(modelShapeAttributes);

            for (var materialIdx = 0; materialIdx < model->MaterialsSpan.Length; materialIdx++)
            {
                var localMaterialIdx = materialIdx;
                var materialPtr = model->MaterialsSpan[localMaterialIdx];
                var colorTableLazy = new Lazy<Pointer<Texture>>(() => GetColorTableTexture(cBase, (int)model->SlotIndex, localMaterialIdx));
                DrawMaterial(materialPtr.Value, materialIdx, colorTableLazy, GetMaterialName(model, localMaterialIdx));
            }
        }
    }

    private void DrawShapeAttributeTable(Model.ShapeAttributeGroup shapeAttributeGroup)
    {
        if (shapeAttributeGroup.AttributeMasks.Length == 0 && shapeAttributeGroup.ShapeMasks.Length == 0)
        {
            return;
        }

        var enabledShapes = Model.GetEnabledValues(shapeAttributeGroup.EnabledShapeMask,
                                                   shapeAttributeGroup.ShapeMasks).ToArray();
        var enabledAttributes = Model.GetEnabledValues(shapeAttributeGroup.EnabledAttributeMask,
                                                       shapeAttributeGroup.AttributeMasks).ToArray();

        if (ImGui.BeginTable("ShapeAttributeTable", 3, ImGuiTableFlags.Borders | ImGuiTableFlags.Resizable))
        {
            ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthFixed, 100);
            ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthFixed, 100);
            ImGui.TableSetupColumn("Enabled", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableHeadersRow();

            foreach (var shape in shapeAttributeGroup.ShapeMasks)
            {
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                ImGui.Text("Shape");
                ImGui.TableSetColumnIndex(1);
                ImGui.Text($"[{shape.id}] {shape.name}");
                ImGui.TableSetColumnIndex(2);
                ImGui.Text(enabledShapes.Contains(shape.name) ? "Yes" : "No");
            }

            foreach (var attribute in shapeAttributeGroup.AttributeMasks)
            {
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                ImGui.Text("Attribute");
                ImGui.TableSetColumnIndex(1);
                ImGui.Text($"[{attribute.id}] {attribute.name}");
                ImGui.TableSetColumnIndex(2);
                ImGui.Text(enabledAttributes.Contains(attribute.name) ? "Yes" : "No");
            }

            ImGui.EndTable();
        }
    }

    private readonly Dictionary<string, ShpkFile> shpkCache = new();
    private void DrawConstantsTable(Pointer<CSMaterial> mtPtr)
    {
        if (mtPtr == null || mtPtr.Value == null)
        {
            return;
        }

        var material = mtPtr.Value;
        var materialParams = material->MaterialParameterCBuffer->TryGetBuffer<float>();
        var shpkName = material->MaterialResourceHandle->ShpkName;
        var shpkPath = $"shader/sm5/shpk/{shpkName}";
        if (!shpkCache.TryGetValue(shpkPath, out var shpk))
        {
            var shpkData = pack.GetFileOrReadFromDisk(shpkPath);
            if (shpkData != null)
            {
                shpk = new ShpkFile(shpkData);
                shpkCache[shpkPath] = shpk;
            }
            else
            {
                throw new Exception($"Failed to load {shpkPath}");
            }
        }

        var orderedMaterialParams = shpk.MaterialParams.Select((x, idx) => (x, idx))
                                        .OrderBy(x => x.idx).ToArray();
        var availWidth = ImGui.GetContentRegionAvail().X;
        if (ImGui.BeginTable("MaterialParams", 6,
                             ImGuiTableFlags.Borders |
                             ImGuiTableFlags.RowBg |
                             ImGuiTableFlags.Hideable |
                             ImGuiTableFlags.Resizable))
        {
            // Set up column headers
            ImGui.TableSetupColumn("ID", ImGuiTableColumnFlags.WidthFixed,
                                   availWidth * 0.05f);
            ImGui.TableSetupColumn("Offset", ImGuiTableColumnFlags.WidthFixed,
                                   availWidth * 0.05f);
            ImGui.TableSetupColumn("Size", ImGuiTableColumnFlags.WidthFixed,
                                   availWidth * 0.05f);
            ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthFixed,
                                   availWidth * 0.3f);
            ImGui.TableSetupColumn("Shader Defaults", ImGuiTableColumnFlags.WidthFixed,
                                   availWidth * 0.25f);
            ImGui.TableSetupColumn("Mtrl CBuf", ImGuiTableColumnFlags.WidthFixed,
                                   availWidth * 0.25f);
            ImGui.TableHeadersRow();

            var constants = Names.GetConstants();
            foreach (var (materialParam, i) in orderedMaterialParams)
            {
                // TODO: This should exist on the in-memory shpk, would be nicer to parse it from there instead of loading the files.
                var shpkDefaults = shpk.MaterialParamDefaults
                                       .Skip(materialParam.ByteOffset / 4)
                                       .Take(materialParam.ByteSize / 4).ToArray();

                var constantBuffer = materialParams.Slice(materialParam.ByteOffset / 4,
                                                          materialParam.ByteSize / 4);

                var nameLookup = $"0x{materialParam.Id:X8}";
                if (constants.TryGetValue(materialParam.Id, out var constName))
                {
                    nameLookup += $" ({constName.Value})";
                }

                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                ImGui.Text(i.ToString());
                ImGui.TableSetColumnIndex(1);
                ImGui.Text($"{materialParam.ByteOffset}");
                ImGui.TableSetColumnIndex(2);
                ImGui.Text($"{materialParam.ByteSize}");
                ImGui.TableSetColumnIndex(3);
                UiUtil.Text(nameLookup, nameLookup);
                ImGui.TableSetColumnIndex(4);
                var shpkDefaultString = string.Join(", ", shpkDefaults.Select(x => x.ToString("F2")));
                ImGui.Text(shpkDefaultString);
                ImGui.TableSetColumnIndex(5);
                var mtrlConstantBufferString = string.Join(", ", constantBuffer.ToArray().Select(x => x.ToString("F2")));
                ImGui.Text(mtrlConstantBufferString);
            }

            ImGui.EndTable();
        }
    }

    private Pointer<Texture> GetColorTableTexture(Pointer<CSCharacterBase> cPtr, int slotIdx, int materialIdx)
    {
        if (cPtr == null || cPtr.Value == null)
        {
            return null;
        }

        var colorTableTexturePtr = cPtr.Value->ColorTableTexturesSpan[ParseMaterialUtil.ResolveColorTableSetIndex(slotIdx, materialIdx)];
        return colorTableTexturePtr;
    }

    private string? GetMaterialName(Pointer<CSModel> mPtr, int materialIdx)
    {
        if (mPtr == null || mPtr.Value == null || mPtr.Value->ModelResourceHandle == null)
        {
            return null;
        }

        var model = mPtr.Value;
        var materialName = model->ModelResourceHandle->GetMaterialFileNameBySlot((uint)materialIdx).ToString();
        return materialName;
    }

    private void DrawMaterial(Pointer<CSMaterial> mtPtr, int materialIdx, Lazy<Pointer<Texture>> getColorTableTexture, string? materialName)
    {
        if (mtPtr == null || mtPtr.Value == null || mtPtr.Value->MaterialResourceHandle == null)
        {
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(1);
            ImGui.Text("Material is null");
            return;
        }

        var material = mtPtr.Value;

        using var materialId = ImRaii.PushId($"{(nint)material}");
        var materialFileName = material->MaterialResourceHandle->FileName.ParseString();
        materialName ??= materialFileName;

        // in same row as model export button, draw button for export material
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            if (ImGui.Button(FontAwesomeIcon.FileExport.ToIconString()))
            {
                ImGui.OpenPopup("ExportMaterialPopup");
            }
        }

        // popup for export options
        if (ImGui.BeginPopupContextItem("ExportMaterialPopup"))
        {
            if (ImGui.MenuItem("Export as mtrl"))
            {
                fileDialog.SaveFileDialog("Save Material", "Material File{.mtrl}", Path.GetFileName(materialFileName), ".mtrl",
                                          (result, path) =>
                                          {
                                              if (!result) return;
                                              var data = pack.GetFileOrReadFromDisk(materialFileName);
                                              if (data == null)
                                              {
                                                  log.LogError(
                                                      "Failed to get material data from pack or disk for {MaterialFileName}",
                                                      materialFileName);
                                                  return;
                                              }

                                              File.WriteAllBytes(path, data);
                                          }, config.ExportDirectory);
            }

            if (ImGui.MenuItem("Export raw textures as pngs"))
            {
                var textureBuffer = new Dictionary<string, SkTexture>();
                for (var i = 0; i < material->TexturesSpan.Length; i++)
                {
                    var textureEntry = material->TexturesSpan[i];
                    if (textureEntry.Texture == null)
                    {
                        continue;
                    }

                    if (i < material->MaterialResourceHandle->TextureCount)
                    {
                        var textureName = material->MaterialResourceHandle->TexturePath(i).ToString();
                        var gpuTex = DxHelper.ExportTextureResource(textureEntry.Texture->Texture);
                        var textureData = gpuTex.Resource.ToTexture();
                        textureBuffer[textureName] = textureData;
                    }
                }

                fileDialog.SaveFolderDialog("Save Textures", Path.GetFileNameWithoutExtension(materialFileName),
                                            (result, path) =>
                                            {
                                                if (!result) return;
                                                Directory.CreateDirectory(path);

                                                foreach (var (name, tex) in textureBuffer)
                                                {
                                                    var fileName = Path.GetFileNameWithoutExtension(name);
                                                    var filePath = Path.Combine(path, $"{fileName}.png");
                                                    using var memoryStream = new MemoryStream();
                                                    using (var bitmap = tex.Bitmap)
                                                    {
                                                        bitmap.Encode(memoryStream, SKEncodedImageFormat.Png, 100);
                                                    }
                                                    var textureBytes = memoryStream.ToArray();
                                                    File.WriteAllBytes(filePath, textureBytes);
                                                }
                                                ExportUtil.OpenExportFolderInExplorer(path, config, CancellationToken.None);
                                            }, config.ExportDirectory);
            }


            ImGui.EndPopup();
        }

        ImGui.TableSetColumnIndex(1);
        if (ImGui.CollapsingHeader(materialName))
        {
            UiUtil.Text($"Material Ptr: {(nint)material:X8}", $"{(nint)material:X8}");
            UiUtil.Text($"Game File Name: {materialName}", materialName);
            UiUtil.Text($"File Name: {materialFileName}", materialFileName);
            ImGui.Text($"Material Index: {materialIdx}");
            ImGui.Text($"Texture Count: {material->TextureCount}");
            ImGui.Text($"Ref Count: {material->RefCount}");
            var shpkName = material->MaterialResourceHandle->ShpkName.ToString();
            UiUtil.Text($"Shader Package: {shpkName}", shpkName);
            ImGui.Text($"Shader Flags: 0x{material->ShaderFlags:X8}");


            var colorTableTexturePtr = getColorTableTexture.Value;
            if (colorTableTexturePtr != null && colorTableTexturePtr.Value != null &&
                ImGui.CollapsingHeader("Color Table"))
            {
                var colorTableTexture = colorTableTexturePtr.Value;
                var colorTable = ParseMaterialUtil.ParseColorTableTexture(colorTableTexture);
                UiUtil.DrawColorTable(colorTable);
            }

            if (ImGui.CollapsingHeader("Constants"))
            {
                DrawConstantsTable(mtPtr);
            }

            for (var texIdx = 0; texIdx < material->TextureCount; texIdx++)
            {
                var textureEntry = material->TexturesSpan[texIdx];
                DrawTexture(material, textureEntry, texIdx);
            }
        }
    }

    private void DrawTexture(CSMaterial* material, CSMaterial.TextureEntry textureEntry, int texIdx)
    {
        if (textureEntry.Texture == null)
        {
            return;
        }

        using var textureId = ImRaii.PushId($"{(nint)textureEntry.Texture}");
        string? textureName = null;
        if (texIdx < material->MaterialResourceHandle->TextureCount)
            textureName = material->MaterialResourceHandle->TexturePath(texIdx).ToString();
        var textureFileName = textureEntry.Texture->FileName.ParseString();
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            if (ImGui.Button(FontAwesomeIcon.FileExport.ToIconString()))
            {
                ImGui.OpenPopup("ExportTexturePopup");
            }
        }

        // popup for export options
        if (ImGui.BeginPopupContextItem("ExportTexturePopup"))
        {
            if (ImGui.MenuItem("Export as png"))
            {
                var defaultFileName = Path.GetFileName(textureFileName);
                defaultFileName = Path.ChangeExtension(defaultFileName, ".png");
                var gpuTex = DxHelper.ExportTextureResource(textureEntry.Texture->Texture);
                var textureData = gpuTex.Resource.ToTexture();
                using var memoryStream = new MemoryStream();
                using (var bitmap = textureData.Bitmap)
                {
                    bitmap.Encode(memoryStream, SKEncodedImageFormat.Png, 100);
                }
                var textureBytes = memoryStream.ToArray();

                fileDialog.SaveFileDialog("Save Texture", "PNG Image{.png}", defaultFileName, ".png",
                                          (result, path) =>
                                          {
                                              if (!result) return;
                                              File.WriteAllBytes(path, textureBytes);
                                          }, config.ExportDirectory);
            }

            if (ImGui.MenuItem("Export as tex"))
            {
                var defaultFileName = Path.GetFileName(textureFileName);
                fileDialog.SaveFileDialog("Save Texture", "TEX File{.tex}", defaultFileName, ".tex",
                                          (result, path) =>
                                          {
                                              if (!result) return;
                                              var data = pack.GetFileOrReadFromDisk(textureFileName);
                                              if (data == null)
                                              {
                                                  log.LogError(
                                                      "Failed to get texture data from pack or disk for {TextureFileName}",
                                                      textureFileName);
                                                  return;
                                              }

                                              File.WriteAllBytes(path, data);
                                          }, config.ExportDirectory);
            }

            ImGui.EndPopup();
        }

        ImGui.TableSetColumnIndex(1);
        if (ImGui.CollapsingHeader(textureName ?? textureFileName))
        {
            UiUtil.Text($"Game File Name: {textureName}", textureName);
            UiUtil.Text($"File Name: {textureFileName}", textureFileName);
            ImGui.Text($"Id: {textureEntry.Id}");
            ImGui.SameLine();
            ImGui.Text($"File Size: {textureEntry.Texture->FileSize}");
            ImGui.Text($"Size: {textureEntry.Texture->Texture->ActualWidth}x{textureEntry.Texture->Texture->ActualHeight}");
            ImGui.Text($"Depth: {textureEntry.Texture->Texture->Depth}");
            ImGui.SameLine();
            ImGui.Text($"Mip Levels: {textureEntry.Texture->Texture->MipLevel}");
            ImGui.SameLine();
            ImGui.Text($"Array Size: {textureEntry.Texture->Texture->ArraySize}");
            ImGui.Text($"Format: {(TexFile.TextureFormat)textureEntry.Texture->Texture->TextureFormat}");

            var availableWidth = ImGui.GetContentRegionAvail().X;
            float displayWidth = textureEntry.Texture->Texture->ActualWidth;
            float displayHeight = textureEntry.Texture->Texture->ActualHeight;
            if (displayWidth > availableWidth)
            {
                var ratio = availableWidth / displayWidth;
                displayWidth *= ratio;
                displayHeight *= ratio;
            }

            var wrap = textureCache.GetOrAdd($"{(nint)textureEntry.Texture->Texture}", () =>
            {
                var gpuTex = DxHelper.ExportTextureResource(textureEntry.Texture->Texture);
                using var bitmap = gpuTex.Resource.ToBitmap();
                var textureData = bitmap.GetPixelSpan();
                var wrap = textureProvider.CreateFromRaw(
                    RawImageSpecification.Rgba32((int)gpuTex.Resource.Width, (int)gpuTex.Resource.Height), textureData,
                    $"Meddle_{(nint)textureEntry.Texture->Texture}_{textureFileName}");
                return wrap;
            });

            ImGui.Image(wrap.Handle, new Vector2(displayWidth, displayHeight));
        }
    }

    private void DrawHumanCharacter(ParsedHumanInfo humanData)
    {
        if (ImGui.CollapsingHeader("Customize Options"))
        {
            var width = ImGui.GetContentRegionAvail().X;
            using var table = ImRaii.Table("##CustomizeTable", 2, ImGuiTableFlags.Borders | ImGuiTableFlags.Resizable);
            ImGui.TableSetupColumn("Params", ImGuiTableColumnFlags.WidthFixed, width * 0.75f);
            ImGui.TableSetupColumn("Data");
            ImGui.TableHeadersRow();

            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            UiUtil.DrawCustomizeParams(humanData.CustomizeParameter);
            ImGui.TableSetColumnIndex(1);
            UiUtil.DrawCustomizeData(humanData.CustomizeData);
            ImGui.Text(humanData.GenderRace.ToString());
        }
    }
}

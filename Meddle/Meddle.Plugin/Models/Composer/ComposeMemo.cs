using SharpGLTF.Geometry;
using SharpGLTF.Materials;
using SharpGLTF.Scenes;
using Meddle.Plugin.Models.Layout;

namespace Meddle.Plugin.Models.Composer;

/// <summary>
/// Results of composition work reused within one export, keyed by what produced them
/// </summary>
public sealed class ComposeMemo
{
    public Dictionary<SceneBuilder, HashSet<IMeshBuilder<MaterialBuilder>>> SceneMeshes { get; } = new();
    public Dictionary<string, Dictionary<int, MaterialBuilder>> BgPartMaterials { get; } = new();
    public Dictionary<nint, IMeshBuilder<MaterialBuilder>[]> MeshBuilders { get; } = new();
    public Dictionary<ParsedTerrainInstance, Dictionary<string, MaterialBuilder>> TerrainMaterials { get; } = new();
}

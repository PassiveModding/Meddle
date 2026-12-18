using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meddle.Formats.Constants;
using Meddle.Formats.Files;
using Meddle.Logging;
using Meddle.Utils.Export;
using Microsoft.Extensions.Logging;
using SharpGLTF.Geometry;
using SharpGLTF.Geometry.VertexTypes;
using SharpGLTF.Materials;
using Mesh = Meddle.Utils.Export.Mesh;

namespace Meddle.Utils;

public record MeshBuilderOptions
{
    public bool EnableWindingFlip { get; init; }
}

public class MeshBuilder
{
    private readonly ILogger logger = MeddleLog.GetLogger<MeshBuilder>();
    private Mesh Mesh { get; }
    private IReadOnlyList<BoneNodeBuilder>? BoneMap { get; }
    private MaterialBuilder MaterialBuilder { get; }
    private RaceDeformer? RaceDeformer { get; }
    public Type GeometryT { get; }
    public Type MaterialT { get; }
    public Type SkinningT { get; }
    public Type VertexBuilderT { get; }
    public Type MeshBuilderT { get; }
    private MeshBuilderOptions Options { get; }

    private IReadOnlyList<PbdFile.Deformer> Deformers { get; }

    private IReadOnlyList<IVertexBuilder> Vertices { get; }

    public MeshBuilder(
        Mesh mesh,
        IReadOnlyList<BoneNodeBuilder>? boneMap,
        MaterialBuilder materialBuilder,
        (GenderRace fromDeform, GenderRace toDeform, RaceDeformer deformer)? raceDeformer,
        MeshBuilderOptions? options = null
    )
    {
        BoneMap = boneMap;
        Mesh = mesh;
        MaterialBuilder = materialBuilder;
        Options = options ?? new MeshBuilderOptions();
        
        GeometryT = GetVertexGeometryType(Mesh.Vertices);
        MaterialT = GetVertexMaterialType(Mesh);
        SkinningT = GetVertexSkinningType(Mesh.Vertices, boneMap is {Count: > 0});
        VertexBuilderT = typeof(VertexBuilder<,,>).MakeGenericType(GeometryT, MaterialT, SkinningT);
        MeshBuilderT =
            typeof(MeshBuilder<,,,>).MakeGenericType(typeof(MaterialBuilder), GeometryT, MaterialT, SkinningT);

        if (raceDeformer != null && BoneMap != null)
        {
            var (from, to, deformer) = raceDeformer.Value;
            RaceDeformer = deformer;
            Deformers = deformer.PbdFile.GetDeformers((ushort)from, (ushort)to).ToList();
        }
        else
        {
            Deformers = [];
        }

        Vertices = BuildVertices();
    }

    private IReadOnlyList<IVertexBuilder> BuildVertices()
    {
        return Mesh.Vertices.Select(BuildVertex).ToList();
        // Parallel impl keep index
        //var vertices = new IVertexBuilder[Mesh.Vertices.Count];
        //Parallel.For(0, Mesh.Vertices.Count, i => { vertices[i] = BuildVertex(Mesh.Vertices[i]); });
        //return vertices;
    }

    /// <summary>Creates a mesh from the given sub mesh.</summary>
    public (IMeshBuilder<MaterialBuilder> builder, Dictionary<int, int> indexMapping) BuildSubMesh(SubMesh subMesh)
    {
        var ret = (IMeshBuilder<MaterialBuilder>)Activator.CreateInstance(MeshBuilderT, string.Empty)!;
        var primitive = ret.UsePrimitive(MaterialBuilder);

        // Build a mapping from XIV index buffer positions to glTF vertex indices
        var indexMapping = new Dictionary<int, int>();

        if (subMesh.IndexCount + subMesh.IndexOffset > Mesh.Indices.Count)
            throw new InvalidOperationException("SubMesh index count is out of bounds.");
        for (var triIdx = 0; triIdx < subMesh.IndexCount; triIdx += 3)
        {
            var o = triIdx + (int)subMesh.IndexOffset;
            var indA = Mesh.Indices[o + 0];
            var indB = Mesh.Indices[o + 1];
            var indC = Mesh.Indices[o + 2];
            var triA = Vertices[indA];
            var triB = Vertices[indB];
            var triC = Vertices[indC];
            
            // Check if winding order matches vertex normals, flip if needed
            // Map the index buffer position to the glTF vertex index
            // Note: AddTriangle returns -1 for degenerate triangles (collapsed/duplicate vertices)
            if (ShouldFlipWinding(Mesh.Vertices[indA], Mesh.Vertices[indB], Mesh.Vertices[indC]))
            {
                // Map to original positions: A->o+0, B->o+1, C->o+2
                var result = primitive.AddTriangle(triA, triC, triB);
                indexMapping[o] = result.A;
                indexMapping[o + 1] = result.C;
                indexMapping[o + 2] = result.B;
            }
            else
            {
                var result = primitive.AddTriangle(triA, triB, triC);
                indexMapping[o] = result.A;
                indexMapping[o + 1] = result.B;
                indexMapping[o + 2] = result.C;
            }
        }

        return (ret, indexMapping);
    }

    /// <summary>Creates a mesh from the entire mesh.</summary>
    public IMeshBuilder<MaterialBuilder> BuildMesh()
    {
        var ret = (IMeshBuilder<MaterialBuilder>)Activator.CreateInstance(MeshBuilderT, string.Empty)!;
        var primitive = ret.UsePrimitive(MaterialBuilder);

        for (var triIdx = 0; triIdx < Mesh.Indices.Count; triIdx += 3)
        {
            var indA = Mesh.Indices[triIdx + 0];
            var indB = Mesh.Indices[triIdx + 1];
            var indC = Mesh.Indices[triIdx + 2];
            var triA = Vertices[indA];
            var triB = Vertices[indB];
            var triC = Vertices[indC];
            
            // Check if winding order matches vertex normals, flip if needed
            if (ShouldFlipWinding(Mesh.Vertices[indA], Mesh.Vertices[indB], Mesh.Vertices[indC]))
            {
                primitive.AddTriangle(triA, triC, triB);
            }
            else
            {
                primitive.AddTriangle(triA, triB, triC);
            }
        }

        return ret;
    }
    
    /// <summary>
    /// Determines if triangle winding should be flipped based on vertex normals.
    /// Returns true if the calculated face normal points opposite to the vertex normals.
    /// </summary>
    private bool ShouldFlipWinding(Vertex vA, Vertex vB, Vertex vC)
    {
        if (!Options.EnableWindingFlip)
            return false;
        // Skip check if we don't have normals or positions
        if (vA.Normals == null || vA.Position == null || 
            vB.Normals == null || vB.Position == null || 
            vC.Normals == null || vC.Position == null)
            return false;
        
        var posA = vA.Position.Value;
        var posB = vB.Position.Value;
        var posC = vC.Position.Value;
        
        // Calculate face normal from triangle geometry
        var edge1 = posB - posA;
        var edge2 = posC - posA;
        var faceNormal = Vector3.Normalize(Vector3.Cross(edge1, edge2));
        
        // Compare with vertex normal
        var vnA = Vector3.Normalize(new Vector3(vA.Normals[0].X, vA.Normals[0].Y, vA.Normals[0].Z));
        var vnB = Vector3.Normalize(new Vector3(vB.Normals[0].X, vB.Normals[0].Y, vB.Normals[0].Z));
        var vnC = Vector3.Normalize(new Vector3(vC.Normals[0].X, vC.Normals[0].Y, vC.Normals[0].Z));
        
        var dotA = Vector3.Dot(faceNormal, vnA);
        var dotB = Vector3.Dot(faceNormal, vnB);
        var dotC = Vector3.Dot(faceNormal, vnC);

        // If the dot product is negative, the normals point in opposite directions
        return dotA < 0 && dotB < 0 && dotC < 0;
    }

    /// <summary>Builds shape keys (known as morph targets in glTF).</summary>
    public IReadOnlyList<string> BuildShapes(IReadOnlyList<ModelShape> shapes, IMeshBuilder<MaterialBuilder> builder, Dictionary<int, int> indexMapping, int subMeshStart, int subMeshEnd)
    {
        var primitive = builder.Primitives.First();
        var primitiveVertices = primitive.Vertices;
        var shapeNames = new List<string>();
        
        foreach (var shape in shapes)
        {
            var vertexList = new List<(IVertexGeometry, IVertexGeometry)>();
            foreach (var shapeMesh in shape.Meshes.Where(m => m.Mesh.MeshIdx == Mesh.MeshIdx))
            {
                foreach (var (baseIdx, otherIdx) in shapeMesh.Values)
                {
                    if (baseIdx < subMeshStart || baseIdx >= subMeshEnd) continue;
                    
                    if (!indexMapping.TryGetValue(baseIdx, out var gltfIndex))
                    {
                        logger.LogDebug("Shape {ShapeName} mapping targets index {BaseIdx} which is not in the index mapping", shape.Name, baseIdx);
                        continue;
                    }

                    // Check for degenerate triangles (AddTriangle returns -1 for collapsed/duplicate vertices)
                    if (gltfIndex == -1)
                    {
                        continue;
                    }

                    if (gltfIndex < 0 || gltfIndex >= primitiveVertices.Count)
                    {
                        logger.LogWarning("Shape {ShapeName} mapping baseIdx {BaseIdx} -> gltfIndex {GltfIndex} is out of range [0, {Count})",
                                          shape.Name, baseIdx, gltfIndex, primitiveVertices.Count);
                        continue;
                    }

                    vertexList.Add((primitiveVertices[gltfIndex].GetGeometry(), Vertices[otherIdx].GetGeometry()));
                }
            }
            
            if (vertexList.Count == 0) continue;

            var morph = builder.UseMorphTarget(shapeNames.Count);
            shapeNames.Add(shape.Name);
            foreach (var (a, b) in vertexList)
            {
                morph.SetVertex(a, b);
            }
        }
        
        // Named morph targets aren't part of the specification, however `MESH.extras.targetNames`
        // is a commonly-accepted means of providing the data.
        builder.Extras = JsonNode.Parse(JsonSerializer.Serialize(new Dictionary<string, string[]>
        {
            { "targetNames", shapeNames.ToArray() }
        }));

        return shapeNames;
    }

    private IVertexBuilder BuildVertex(Vertex vertex)
    {
        var skinning = CreateSkinningParamCache(vertex, BoneMap, SkinningT, out var skinningWeights);

        var vertexBuilderParams = new object[]
        {
            CreateGeometryParamCache(vertex, GeometryT, skinningWeights),
            CreateMaterialParamCache(vertex, MaterialT),
            skinning
        };
        return (IVertexBuilder)Activator.CreateInstance(VertexBuilderT, vertexBuilderParams)!;
    }

    /// <summary>Obtain the correct geometry type for a given set of vertices.</summary>
    private static Type GetVertexGeometryType(IReadOnlyList<Vertex> vertex)
    {
        if (vertex.Count == 0)
        {
            return typeof(VertexPosition);
        }

        if (vertex[0].Binormals != null)
        {
            return typeof(VertexPositionNormalTangent);
        }

        if (vertex[0].Normals != null)
        {
            return typeof(VertexPositionNormal);
        }

        return typeof(VertexPosition);
    }
    
    private IVertexGeometry CreateGeometryParamCache(Vertex vertex, Type type, IReadOnlyList<(int, float)> skinningWeights)
    {
        var position = vertex.Position!.Value;
        var currentPos = position;

        if (Deformers.Count > 0 && RaceDeformer != null)
        {
            foreach (var deformer in Deformers)
            {
                var deformedPos = Vector3.Zero;

                foreach (var (idx, weight) in skinningWeights)
                {
                    if (weight == 0) continue;

                    var deformPos = RaceDeformer.DeformVertex(deformer, idx, currentPos);
                    if (deformPos != null) deformedPos += deformPos.Value * weight;
                }

                currentPos = deformedPos;
            }
        }
        
        // ReSharper disable CompareOfFloatsByEqualityOperator
        switch (type)
        {
            case not null when type == typeof(VertexPosition):
                return new VertexPosition(currentPos);
            case not null when type == typeof(VertexPositionNormal):
                return new VertexPositionNormal(currentPos, vertex.Normals![0].SanitizeNormal());
            case not null when type == typeof(VertexPositionNormalTangent):
                // Tangent W should be 1 or -1, but sometimes XIV has their -1 as 0?
            {
                //var bitangent = (vertex.Binormals[0] with { W = vertex.Binormals[0].W == 1 ? 1 : -1 });
                var bitangent = vertex.Binormals![0] * 2 - Vector4.One;
                
                return new VertexPositionNormalTangent(currentPos, 
                                                    vertex.Normals![0].SanitizeNormal(), 
                                                    bitangent.SanitizeTangent());
            } 
            default:
                if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug("Unknown vertex type, defaulting to VertexPosition {Vertex}", JsonSerializer.Serialize(vertex, new JsonSerializerOptions
                    {
                        WriteIndented = true,
                        IncludeFields = true
                    }));
                }
                return new VertexPosition(vertex.Position!.Value);
        }
        // ReSharper restore CompareOfFloatsByEqualityOperator
    }

    /// <summary>Obtain the correct material type for a set of vertices.</summary>
    private Type GetVertexMaterialType(Mesh mesh)
    {
        var vertices = mesh.Vertices;
        if (vertices.Count == 0)
        {
            return typeof(VertexColor1);
        }

        var firstVertex = vertices[0];
        var type = (firstVertex.Colors?.Length, firstVertex.TexCoords?.Length) switch
        {
            // Note: some terrain use more texcoords, export limits to 4
            (>= 2, null or 0) => typeof(VertexColor2),
            (>= 2, 1) => typeof(VertexColor2Texture1),
            (>= 2, 2) => typeof(VertexColor2Texture2),
            (>= 2, 3) => typeof(VertexColor2Texture3),
            (>= 2, >= 4) => typeof(VertexColor2Texture4),
            (1, null or 0) => typeof(VertexColor1),
            (1, 1) => typeof(VertexColor1Texture1),
            (1, 2) => typeof(VertexColor1Texture2),
            (1, 3) => typeof(VertexColor1Texture3),
            (1, >= 4) => typeof(VertexColor1Texture4),
            (null or 0, null or 0) => typeof(VertexEmpty),
            (null or 0, 1) => typeof(VertexTexture1),
            (null or 0, 2) => typeof(VertexTexture2),
            (null or 0, 3) => typeof(VertexTexture3),
            (null or 0, >= 4) => typeof(VertexTexture4),
            _ => null
        };

        
        StringBuilder warnings = new StringBuilder();
        if (firstVertex.TexCoords?.Length > 4)
        {
            warnings.AppendLine($"Vertex has more than 4 texture coordinates, only the first 4 will be used. TexCoords: {firstVertex.TexCoords.Length}");
        }
        
        if (firstVertex.Colors?.Length > 2)
        {
            warnings.AppendLine($"Vertex has more than 2 color sets, only the first 2 will be used. Colors: {firstVertex.Colors.Length}");
        }

        if (type == null)
        {
            warnings.AppendLine($"Unknown vertex type, defaulting to VertexColor1. Colors: {firstVertex.Colors?.Length}, TexCoords: {firstVertex.TexCoords?.Length}");
            type = typeof(VertexColor1);
        }
        
        if (warnings.Length > 0 && logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug("[{Path}] Mesh {MeshIdx}\n{Warnings}\n{Vertex}",
                            mesh.Path,
                            mesh.MeshIdx,
                            warnings.ToString().TrimEnd(),
                            JsonSerializer.Serialize(firstVertex, new JsonSerializerOptions
                            {
                                WriteIndented = true,
                                IncludeFields = true
                            }));
        }
        
        return type;
    }
    
    private static Vector4 GetColor(Vertex vertex)
    {
        return vertex.Colors?[0] ?? new Vector4(1, 1, 1, 1);
    }
    
    private static IVertexMaterial CreateMaterialParamCache(Vertex vertex, Type type)
    {
        if (type == typeof(VertexColor2))
        {
            return new VertexColor2(GetColor(vertex), vertex.Colors![1]);
        }
        
        if (type == typeof(VertexColor2Texture1))
        {
            return new VertexColor2Texture1(GetColor(vertex), vertex.Colors![1], vertex.TexCoords![0]);
        }
        
        if (type == typeof(VertexColor2Texture2))
        {
            return new VertexColor2Texture2(GetColor(vertex), vertex.Colors![1], vertex.TexCoords![0], vertex.TexCoords![1]);
        }
        
        if (type == typeof(VertexColor2Texture3))
        {
            return new VertexColor2Texture3(GetColor(vertex), vertex.Colors![1], vertex.TexCoords![0], vertex.TexCoords![1], vertex.TexCoords![2]);
        }
        
        if (type == typeof(VertexColor2Texture4))
        {
            return new VertexColor2Texture4(GetColor(vertex), vertex.Colors![1], vertex.TexCoords![0], vertex.TexCoords![1], vertex.TexCoords![2],
                                            vertex.TexCoords![3]);
        }
        
        if (type == typeof(VertexColor1))
        {
            return new VertexColor1(GetColor(vertex));
        }
        
        if (type == typeof(VertexColor1Texture1))
        {
            return new VertexColor1Texture1(GetColor(vertex), vertex.TexCoords![0]);
        }
        
        if (type == typeof(VertexColor1Texture2))
        {
            return new VertexColor1Texture2(GetColor(vertex), vertex.TexCoords![0], vertex.TexCoords![1]);
        }
        
        if (type == typeof(VertexColor1Texture3))
        {
            return new VertexColor1Texture3(GetColor(vertex), vertex.TexCoords![0], vertex.TexCoords![1], vertex.TexCoords![2]);
        }
        
        if (type == typeof(VertexColor1Texture4))
        {
            return new VertexColor1Texture4(GetColor(vertex), vertex.TexCoords![0], vertex.TexCoords![1], vertex.TexCoords![2], vertex.TexCoords![3]);
        }
        
        if (type == typeof(VertexTexture1))
        {
            return new VertexTexture1(vertex.TexCoords![0]);
        }
        
        if (type == typeof(VertexTexture2))
        {
            return new VertexTexture2(vertex.TexCoords![0], vertex.TexCoords[1]);
        }
        
        if (type == typeof(VertexTexture3))
        {
            return new VertexTexture3(vertex.TexCoords![0], vertex.TexCoords[1], vertex.TexCoords[2]);
        }
        
        if (type == typeof(VertexTexture4))
        {
            return new VertexTexture4(vertex.TexCoords![0], vertex.TexCoords[1], vertex.TexCoords[2], vertex.TexCoords[3]);
        }
        
        return new VertexEmpty();
    }
    
    private static Type GetVertexSkinningType(IReadOnlyList<Vertex> vertex, bool isSkinned)
    {
        if (vertex.Count == 0 || !isSkinned)
        {
            return typeof(VertexEmpty);
        }

        var blendIndices = vertex[0].BlendIndices;
        return blendIndices?.Length switch
        {
            4 => typeof(VertexJoints4),
            8 => typeof(VertexJoints8),
            _ => typeof(VertexEmpty)
        };
    }
    
    private IVertexSkinning CreateSkinningParamCache(Vertex vertex, IReadOnlyList<BoneNodeBuilder>? boneMap, Type type, out List<(int, float)> skinningWeights)
    {
        skinningWeights = new List<(int, float)>();
        if (type == typeof(VertexEmpty) || boneMap is not {Count: > 0})
        {
            return new VertexEmpty();  
        }
        
        if (vertex.BlendIndices == null)
            throw new InvalidOperationException("Vertex has no blend indices data.");
        for (var k = 0; k < vertex.BlendIndices.Length; k++)
        {
            var boneIndex = vertex.BlendIndices[k];
            var boneWeight = vertex.BlendWeights != null ? vertex.BlendWeights![k] : 0;
            
            if (Mesh.BoneTable == null) continue;
            var boneName = Mesh.BoneTable[boneIndex];
            var boneNode = boneMap.FirstOrDefault(x => x.BoneName.Equals(boneName, StringComparison.Ordinal));
            if (boneNode == null)
            {
                if (boneWeight == 0) continue;
                logger.LogDebug("Bone {BoneName} not found in bone map for {Mesh} but has weight {Weight}", boneName, Mesh.MeshIdx, boneWeight);
                continue;
            }
            
            // map bone to index within boneMap
            var mappedBoneIndex = 0;
            for (var i = 0; i < boneMap.Count; i++)
            {
                if (boneMap[i].BoneName.Equals(boneName, StringComparison.Ordinal))
                {
                    mappedBoneIndex = i;
                    break;
                }
            }
            
            skinningWeights.Add((mappedBoneIndex, boneWeight));
        }
        
        return type switch
        {
            not null when type == typeof(VertexJoints4) => new VertexJoints4(skinningWeights.ToArray()),
            not null when type == typeof(VertexJoints8) => new VertexJoints8(skinningWeights.ToArray()),
            _ => new VertexEmpty()
        };
    }

    // private static Vector3 ToVec3(Vector4 v) => new(v.X, v.Y, v.Z);
    // private static (Vector2 XY, Vector2 ZW) ToVec2(Vector4 v) => (new(v.X, v.Y), new(v.Z, v.W));
}

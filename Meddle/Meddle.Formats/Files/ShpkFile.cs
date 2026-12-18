// ReSharper disable InconsistentNaming

using System.Diagnostics.CodeAnalysis;

namespace Meddle.Formats.Files;

[SuppressMessage("ReSharper", "RedundantAssignment")]
public class ShpkFile
{
    public const uint ShPkMagic = 0x6B506853u; // bytes of ShPk
    private const uint Dx9Magic  = 0x00395844u; // bytes of DX9\0
    private const uint Dx11Magic = 0x31315844u; // bytes of DX11

    private const uint Shpk13_1 = 0x0D01;
    private const uint Shpk14_1 = 0x0E01;
    
    public const uint MaterialParamsConstantId = 0x64D12851u; // g_MaterialParameter is a cbuffer filled from the ad hoc section of the mtrl
    
    public ShpkFile(byte[] data) : this(new Span<byte>(data))
    {
    }
    
    public ShpkHeader FileHeader;

    public uint? HullShaderCount;
    public uint? DomainShaderCount;
    public uint? GeometryShaderCount;

    public uint? Unk141A;
    //public byte[] Blobs;
    //public byte[] Strings;
    public Shader[] VertexShaders;
    public Shader[] PixelShaders;
    public Shader[] HullShaders = [];
    public Shader[] DomainShaders = [];
    public Shader[] GeometryShaders = [];
    public MaterialParam[] MaterialParams;
    public float[] MaterialParamDefaults;
    public Resource[] Constants;
    public Resource[] Samplers;
    public Resource[] Textures;
    public Resource[] Uavs;
    public Key[] SystemKeys;
    public Key[] SceneKeys;
    public Key[] MaterialKeys;
    public Key[] SubViewKeys;
    public Node[] Nodes;
    public NodeAlias[] NodeAliases;
    
    public enum DxVersion : uint
    {
        Dx9 = Dx9Magic,
        Dx11 = Dx11Magic
    }
    
    
    private readonly byte[] data;
    public ReadOnlySpan<byte> RawData => data;
    private readonly int remainingOffset;
    public ReadOnlySpan<byte> RemainingData => data.AsSpan()[remainingOffset..];
    public ShpkFile(ReadOnlySpan<byte> data)
    {
        this.data = data.ToArray();
        var reader = new SpanBinaryReader(data);
        var magic = reader.ReadUInt32();
        if (magic != ShPkMagic)
            throw new Exception("Invalid SHPK magic");
        
        FileHeader = reader.Read<ShpkHeader>();
        
        if (data.Length != FileHeader.Length)
            throw new Exception("Invalid SHPK length");

        if (FileHeader.Version >= Shpk13_1)
        {
            HullShaderCount = reader.ReadUInt32();
            DomainShaderCount = reader.ReadUInt32();
            GeometryShaderCount = reader.ReadUInt32();
        }
        if (FileHeader.Version >= Shpk14_1)
        {
            Unk141A = reader.ReadUInt32();
        }
        
        // var blobs = data[(int)FileHeader.BlobsOffset..(int)FileHeader.StringsOffset];
        // var strings = data[(int)FileHeader.StringsOffset..];
        
        VertexShaders = new Shader[FileHeader.VertexShaderCount];
        PixelShaders = new Shader[FileHeader.PixelShaderCount];

        for (var i = 0; i < FileHeader.VertexShaderCount; i++)
        {
            VertexShaders[i] = ReadShader(ref reader, Shader.ShaderType.Vertex);
        }

        for (var i = 0; i < FileHeader.PixelShaderCount; i++)
        {
            PixelShaders[i] = ReadShader(ref reader, Shader.ShaderType.Pixel);
        }

        // only watercaustics has any (geometry), they follow the pixel shaders in this order
        HullShaders = new Shader[HullShaderCount ?? 0];
        DomainShaders = new Shader[DomainShaderCount ?? 0];
        GeometryShaders = new Shader[GeometryShaderCount ?? 0];
        for (var i = 0; i < HullShaders.Length; i++)
            HullShaders[i] = ReadShader(ref reader, Shader.ShaderType.Hull);
        for (var i = 0; i < DomainShaders.Length; i++)
            DomainShaders[i] = ReadShader(ref reader, Shader.ShaderType.Domain);
        for (var i = 0; i < GeometryShaders.Length; i++)
            GeometryShaders[i] = ReadShader(ref reader, Shader.ShaderType.Geometry);

        MaterialParams = reader.Read<MaterialParam>(FileHeader.MaterialParamCount).ToArray();
        if (FileHeader.HasMatParamDefaults != 0)
        {
            var size = FileHeader.MaterialParamsSize >> 2;
            MaterialParamDefaults = reader.Read<float>((int)size).ToArray();
        }
        else
        {
            MaterialParamDefaults = [];
        }
        
        Constants = reader.Read<Resource>(FileHeader.ConstantCount).ToArray();
        Samplers = reader.Read<Resource>(FileHeader.SamplerCount).ToArray();
        Textures = reader.Read<Resource>(FileHeader.TextureCount).ToArray();
        Uavs = reader.Read<Resource>(FileHeader.UavCount).ToArray();
        
        SystemKeys = reader.Read<Key>((int)FileHeader.SystemKeyCount).ToArray();
        SceneKeys = reader.Read<Key>((int)FileHeader.SceneKeyCount).ToArray();
        MaterialKeys = reader.Read<Key>((int)FileHeader.MaterialKeyCount).ToArray();

        SubViewKeys =
        [
            new Key {Id = 1, DefaultValue = reader.ReadUInt32()},
            new Key {Id = 2, DefaultValue = reader.ReadUInt32()}
        ];
        

        Nodes = new Node[FileHeader.NodeCount];

        for (var i = 0; i < FileHeader.NodeCount; i++)
        {
            var selector = reader.ReadUInt32();
            var passCount = reader.ReadUInt32();
            var passIndices = reader.Read<byte>(16).ToArray();
            uint? unk131E = null;
            uint? unk131F = null;
            if (FileHeader.Version >= Shpk13_1)
            {
                unk131E = reader.ReadUInt32();
                unk131F = reader.ReadUInt32();
            }
            
            var systemKeys = reader.Read<uint>(SystemKeys.Length).ToArray();
            var sceneKeys = reader.Read<uint>(SceneKeys.Length).ToArray();
            var materialKeys = reader.Read<uint>(MaterialKeys.Length).ToArray();
            var subViewKeys = reader.Read<uint>(SubViewKeys.Length).ToArray();
            Pass[] passes = new Pass[passCount];
            for (var j = 0; j < passCount; j++)
            {
                passes[j] = ReadPass(ref reader);
            }
        
            Nodes[i] = new Node
            {
                Selector = selector,
                PassIndices = passIndices,
                Unk131E = unk131E,
                Unk131F = unk131F,
                SystemKeys = systemKeys,
                SceneKeys = sceneKeys,
                MaterialKeys = materialKeys,
                SubViewKeys = subViewKeys,
                Passes = passes
            };
        }
        
        NodeAliases = reader.Read<NodeAlias>((int)FileHeader.NodeAliasCount).ToArray();
        
        remainingOffset = reader.Position;
    }
    
    public Pass ReadPass(ref SpanBinaryReader r)
    {
        var id = r.ReadUInt32();
        var vertexShader = r.ReadUInt32();
        var pixelShader = r.ReadUInt32();
        uint? hullShader = null;
        uint? domainShader = null;
        uint? geometryShader = null;
        if (FileHeader.Version >= Shpk13_1)
        {
            hullShader = r.ReadUInt32();
            domainShader = r.ReadUInt32();
            geometryShader = r.ReadUInt32();
        }
        
        return new Pass
        {
            Id = id,
            VertexShader = vertexShader,
            PixelShader = pixelShader,
            HullShader = hullShader,
            DomainShader = domainShader,
            GeometryShader = geometryShader
        };
    }

    public Shader ReadShader(ref SpanBinaryReader r, Shader.ShaderType type)
    {
        var definition = r.Read<Shader.ShaderDefinition>();
        uint? unk131d = null;
        if (FileHeader.Version >= Shpk13_1)
        {
            unk131d = r.ReadUInt32();
        }

        var constants = r.Read<Resource>(definition.ConstantCount).ToArray();
        var samplers = r.Read<Resource>(definition.SamplerCount).ToArray();
        var uavs = r.Read<Resource>(definition.UavCount).ToArray();
        var textures = r.Read<Resource>(definition.TextureCount).ToArray();
        
        var fullBlob = data.AsSpan()[(int)FileHeader.BlobsOffset..(int)FileHeader.StringsOffset];
        var rawBlob = fullBlob.Slice((int)definition.BlobOffset, (int)definition.BlobSize);

        var size = definition.BlobSize;
        var additionalHeaderSize = 0;
        if (type == Shader.ShaderType.Vertex && size >= 4)
        {
            size -= sizeof(uint);
            additionalHeaderSize += sizeof(uint);
        }

        if (type == Shader.ShaderType.Vertex && FileHeader.DxVersion == DxVersion.Dx11 && size >= 4)
        {
            size -= sizeof(uint);
            additionalHeaderSize += sizeof(uint);
        }
        
        var additionalHeader = rawBlob[..additionalHeaderSize];
        var shaderBlob = rawBlob[additionalHeaderSize..];

        return new Shader
        {
            Definition = definition,
            Unk131D = unk131d,
            Constants = constants,
            Samplers = samplers,
            Uavs = uavs,
            Textures = textures,
            AdditionalHeader = additionalHeader.ToArray(),
            Blob = shaderBlob.ToArray()
        };
    }
    
    public struct Pass
    {
        public uint Id;
        public uint VertexShader;
        public uint PixelShader;
        public uint? HullShader;
        public uint? DomainShader;
        public uint? GeometryShader;
    }

    public struct Key
    {
        public uint   Id;
        public uint   DefaultValue;
    }

    public struct Node
    {
        public uint   Selector;
        public byte[] PassIndices;
        public uint?  Unk131E;
        public uint?  Unk131F;
        public uint[] SystemKeys;
        public uint[] SceneKeys;
        public uint[] MaterialKeys;
        public uint[] SubViewKeys;
        public Pass[] Passes;
    }
    
    public struct NodeAlias
    {
        public uint Selector;
        public uint Alias;
    }
    
    public struct Resource
    {
        public uint Id;
        public uint StringOffset;
        public uint StringSize;
        public ushort Slot;
        public ushort Size;
    }
    
    public struct Shader
    {
        public enum ShaderType
        {
            Vertex,
            Pixel,
            Hull,
            Domain,
            Geometry
        }
        
        public struct ShaderDefinition
        {
            public uint BlobOffset;
            public uint BlobSize;
            public ushort ConstantCount;
            public ushort SamplerCount;
            public ushort UavCount;
            public ushort TextureCount;
        }
        
        public ShaderDefinition Definition;
        public uint? Unk131D;
        public Resource[] Constants;
        public Resource[] Samplers;
        public Resource[] Uavs;
        public Resource[] Textures;
        public byte[] AdditionalHeader;
        public byte[] Blob;
    }

    public record struct MaterialParam
    {
        public uint   Id;
        public ushort ByteOffset;
        public ushort ByteSize;
    }

    public struct ShpkHeader
    {
        public uint Version;
        public DxVersion DxVersion;
        public uint Length;
        public uint BlobsOffset;
        public uint StringsOffset;
        public uint VertexShaderCount;
        public uint PixelShaderCount;
        public uint MaterialParamsSize;
        public ushort MaterialParamCount;
        public ushort HasMatParamDefaults;
        public ushort ConstantCount;
        public ushort Unk1;
        public ushort SamplerCount;
        public ushort TextureCount;
        public ushort UavCount;
        public ushort Unk2;
        public uint SystemKeyCount;
        public uint SceneKeyCount;
        public uint MaterialKeyCount;
        public uint NodeCount;
        public uint NodeAliasCount;
    }
}

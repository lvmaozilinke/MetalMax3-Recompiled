using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NTRModern;
using Silk.NET.Vulkan;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace NDSRenderer;

public sealed unsafe partial class FrameRenderer
{
    public static bool Hw3DEnabled = false;
    public static int Hw3DDebugMode = 0;
    public static bool Hw3DCheckRequested = false;
    public static int Hw3DCheckRemaining = 0;

    private const int Hw3DWidth = 256;
    private const int Hw3DHeight = 192;
    private const int Hw3DAtlasSize = 1024;
    private const int Hw3DAtlasStagingBytes = Hw3DAtlasSize * Hw3DAtlasSize * 4;
    private const int Hw3DVertexBytes = 56; // 10 floats + 4 uints
    private const int Hw3DVertexCapacity = 32768;
    private const int Hw3DUniformWords = 68; // 4 header + 32 fog + 32 toon
    private const int Hw3DUniformBytes = Hw3DUniformWords * sizeof(uint);
    private const int Hw3DOutputOffsetBytes = 6 * Hw3DWidth * Hw3DHeight * sizeof(uint);
    private ulong Hw3DOutputOffsetBytesDynamic => 6UL * _hw3dTargetWidth * _hw3dTargetHeight * sizeof(uint);

    private static readonly uint[] Hw3DBankOffsets = [0x00000, 0x20000, 0x40000, 0x60000, 0x80000, 0x90000, 0x94000, 0x98000, 0xA0000];
    private static readonly uint[] Hw3DBankSizes = [0x20000, 0x20000, 0x20000, 0x20000, 0x10000, 0x04000, 0x04000, 0x08000, 0x04000];

    [StructLayout(LayoutKind.Sequential)]
    private struct Hw3DVertex
    {
        public float NdcX, NdcY;
        public float Depth;
        public float W;
        public float R, G, B, A;
        public float U, V;
        public uint TexXY;
        public uint TexWH;
        public uint Flags;
        public uint Reserved;
    }

    private readonly struct Hw3DOpaqueBatch(int startVertex, int vertexCount, bool depthEqual)
    {
        public readonly int StartVertex = startVertex;
        public readonly int VertexCount = vertexCount;
        public readonly bool DepthEqual = depthEqual;
    }

    private readonly struct Hw3DTranslucentBatch(int startVertex, int vertexCount, bool updatesDepth, bool depthEqual)
    {
        public readonly int StartVertex = startVertex;
        public readonly int VertexCount = vertexCount;
        public readonly bool UpdatesDepth = updatesDepth;
        public readonly bool DepthEqual = depthEqual;
    }

    private struct Hw3DAtlasEntry
    {
        public ushort X;
        public ushort Y;
        public ushort Width;
        public ushort Height;
        public ulong ContentHash;
        public int LastSeenFrame;
    }

    private const int Hw3DWindowCount = 3;

    private DescriptorPool _hw3dDescriptorPool;
    private DescriptorSetLayout _hw3dSetLayout;
    private DescriptorSet _hw3dSet;
    private PipelineLayout _hw3dLayout;
    private RenderPass _hw3dRenderPass;
    private readonly Framebuffer[] _hw3dFramebuffer = new Framebuffer[Hw3DWindowCount];
    private readonly Image[] _hw3dColor = new Image[Hw3DWindowCount];
    private readonly DeviceMemory[] _hw3dColorMemory = new DeviceMemory[Hw3DWindowCount];
    private readonly ImageView[] _hw3dColorView = new ImageView[Hw3DWindowCount];
    private readonly Image[] _hw3dDepth = new Image[Hw3DWindowCount];
    private readonly DeviceMemory[] _hw3dDepthMemory = new DeviceMemory[Hw3DWindowCount];
    private readonly ImageView[] _hw3dDepthView = new ImageView[Hw3DWindowCount];
    private Pipeline _hw3dOpaque;
    private Pipeline _hw3dOpaqueNoWrite;
    private Pipeline _hw3dTranslucentNoWrite;
    private Pipeline _hw3dTranslucentWrite;
    private Pipeline _hw3dOpaqueEqual;
    private Pipeline _hw3dOpaqueNoWriteEqual;
    private Pipeline _hw3dTranslucentNoWriteEqual;
    private Pipeline _hw3dTranslucentWriteEqual;

    // Pass 2: Fullscreen-triangle pure-graphics pack pass (avoids Adreno 640 image-compute ErrorUnknown).
    private DescriptorSetLayout _hw3dPackSetLayout;
    private readonly DescriptorSet[] _hw3dPackSets = new DescriptorSet[Hw3DWindowCount];
    private PipelineLayout _hw3dPackLayout;
    private RenderPass _hw3dPackRenderPass;
    private readonly Framebuffer[] _hw3dPackFramebuffer = new Framebuffer[Hw3DWindowCount];
    private readonly Image[] _hw3dPacked = new Image[Hw3DWindowCount];
    private readonly DeviceMemory[] _hw3dPackedMemory = new DeviceMemory[Hw3DWindowCount];
    private readonly ImageView[] _hw3dPackedView = new ImageView[Hw3DWindowCount];
    private Pipeline _hw3dPackPipeline;

    // 1024x1024 NDS decoded RGBA8 texture atlas + UBO.
    private Image _hw3dAtlas;
    private DeviceMemory _hw3dAtlasMemory;
    private ImageView _hw3dAtlasView;
    private bool _hw3dAtlasInitialized;
    private Buffer _hw3dAtlasStagingBuffer;
    private DeviceMemory _hw3dAtlasStagingMemory;
    private byte* _hw3dAtlasStagingPtr;
    private Buffer _hw3dUniformBuffer;
    private DeviceMemory _hw3dUniformMemory;
    private uint* _hw3dUniformPtr;

    private Buffer _hw3dVertexBuffer;
    private DeviceMemory _hw3dVertexMemory;
    private Hw3DVertex* _hw3dVertices;
    private bool _hw3dAvailable;
    private int _hw3dScale = 1;
    private uint _hw3dTargetWidth = Hw3DWidth;
    private uint _hw3dTargetHeight = Hw3DHeight;
    private long _hw3dPackTicks;
    private long _hw3dLastStatsTicks;
    private static long s_hw3dFrames;
    private static long s_hw3dDrawFrames;
    private static long s_hw3dPackTicks;

    private Buffer _hw3dCheckComputeBuffer;
    private DeviceMemory _hw3dCheckComputeMemory;
    private nint _hw3dCheckComputePtr;
    private Buffer _hw3dCheckHwBuffer;
    private DeviceMemory _hw3dCheckHwMemory;
    private nint _hw3dCheckHwPtr;
    private bool _hw3dCheckAwaitingReadback;
    private uint _hw3dCheckClearPixel;
    private uint _hw3dCheckMargin;
    private bool _hw3dDirectColorValid;
    private uint _hw3dDirectMargin;

    private int _hw3dOpaqueVertexCount;
    private int _hw3dTranslucentVertexCount;
    private readonly List<Hw3DOpaqueBatch> _hw3dOpaqueBatches = new(16);
    private readonly List<Hw3DTranslucentBatch> _hw3dTranslucentBatches = new(64);
    private struct Hw3DWindowPass
    {
        public uint WindowIndex;
        public int OpaqueStart;
        public int OpaqueCount;
        public int OpaqueBatchStart;
        public int OpaqueBatchCount;
        public int TranslucentBatchStart;
        public int TranslucentBatchCount;
    }
    private readonly Hw3DWindowPass[] _hw3dWindowPasses = new Hw3DWindowPass[3];
    private int _hw3dWindowPassCount;
    // 飞行记录仪诊断计数（零分配，按秒取走清零）：追踪贴图图集重置/未命中与顶点越界/异常 W
    private long _hw3dDiagAtlasResets;
    private long _hw3dDiagAtlasMisses;
    private long _hw3dDiagYNegVerts;
    private long _hw3dDiagYOverVerts;
    private long _hw3dDiagWNonPosVerts;
    private int _hw3dDiagLastMainPolys;
    private int _hw3dDiagLastMarginPolys;
    private int _hw3dDiagLastWindowPasses;

    /// <summary>取走并清零 Hw3D 异常/越界诊断计数，供 Android 飞行记录仪每秒汇总。</summary>
    public void TakeHw3DDiagStats(
        out long atlasResets,
        out long atlasMisses,
        out long yNegVerts,
        out long yOverVerts,
        out long wNonPosVerts,
        out int mainPolys,
        out int marginPolys,
        out int windowPasses)
    {
        atlasResets = Interlocked.Exchange(ref _hw3dDiagAtlasResets, 0);
        atlasMisses = Interlocked.Exchange(ref _hw3dDiagAtlasMisses, 0);
        yNegVerts = Interlocked.Exchange(ref _hw3dDiagYNegVerts, 0);
        yOverVerts = Interlocked.Exchange(ref _hw3dDiagYOverVerts, 0);
        wNonPosVerts = Interlocked.Exchange(ref _hw3dDiagWNonPosVerts, 0);
        mainPolys = _hw3dDiagLastMainPolys;
        marginPolys = _hw3dDiagLastMarginPolys;
        windowPasses = _hw3dDiagLastWindowPasses;
    }

    // CPU Atlas cache & per-frame VRAM 1KB lookup tables.
    private readonly Dictionary<ulong, Hw3DAtlasEntry> _hw3dAtlasCache = new(128);
    private readonly List<BufferImageCopy> _hw3dPendingUploads = new(32);
    private int _hw3dAtlasCursorX;
    private int _hw3dAtlasCursorY;
    private int _hw3dAtlasShelfHeight;
    private int _hw3dAtlasStagingOffset;
    private int _hw3dFrameIndex;
    private readonly int[] _hw3dTexKbOffsets = new int[512];
    private readonly int[] _hw3dPalKbOffsets = new int[128];
    private readonly byte[] _hw3dLine0VramCnt = new byte[9];
    private int _hw3dLine0LayoutOffset;
    private int _hw3dCopiesByteOffset;

    public void TakeHw3DStats(out long frames, out long draws, out double packMs)
    {
        frames = Interlocked.Exchange(ref s_hw3dFrames, 0);
        draws = Interlocked.Exchange(ref s_hw3dDrawFrames, 0);
        long ticks = Interlocked.Exchange(ref s_hw3dPackTicks, 0);
        packMs = frames > 0 ? ticks * 1000.0 / Stopwatch.Frequency / frames : 0;
    }

    private void CreateHw3DResources()
    {
        try
        {
            long start = Stopwatch.GetTimestamp();

            // 1024x1024 texture atlas (offscreen targets are created after RenderPasses via CreateHw3DTargets).
            CreateHw3DImage(Hw3DAtlasSize, Hw3DAtlasSize, Format.R8G8B8A8Unorm,
                ImageUsageFlags.TransferDstBit | ImageUsageFlags.SampledBit,
                ImageAspectFlags.ColorBit, out _hw3dAtlas, out _hw3dAtlasMemory, out _hw3dAtlasView);
            _hw3dAtlasInitialized = false;

            // Uniform buffer + Atlas staging buffer + Vertex buffer + hw3dcheck readback buffers.
            _hw3dUniformBuffer = CreateBuffer(Hw3DUniformBytes, BufferUsageFlags.UniformBufferBit,
                MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, out _hw3dUniformMemory);
            void* uniformMapped;
            VulkanDevice.Check(_vulkan.Api.MapMemory(_vulkan.Device, _hw3dUniformMemory, 0, Hw3DUniformBytes, 0, &uniformMapped), "vkMapMemory(hw3d ubo)");
            _hw3dUniformPtr = (uint*)uniformMapped;

            _hw3dAtlasStagingBuffer = CreateBuffer(Hw3DAtlasStagingBytes, BufferUsageFlags.TransferSrcBit,
                MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, out _hw3dAtlasStagingMemory);
            void* atlasMapped;
            VulkanDevice.Check(_vulkan.Api.MapMemory(_vulkan.Device, _hw3dAtlasStagingMemory, 0, Hw3DAtlasStagingBytes, 0, &atlasMapped), "vkMapMemory(hw3d atlas staging)");
            _hw3dAtlasStagingPtr = (byte*)atlasMapped;

            _hw3dVertexBuffer = CreateBuffer(Hw3DVertexCapacity * Hw3DVertexBytes,
                BufferUsageFlags.VertexBufferBit, MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit,
                out _hw3dVertexMemory);
            void* mapped;
            VulkanDevice.Check(_vulkan.Api.MapMemory(_vulkan.Device, _hw3dVertexMemory, 0,
                (ulong)(Hw3DVertexCapacity * Hw3DVertexBytes), 0, &mapped), "vkMapMemory(hw3d vertices)");
            _hw3dVertices = (Hw3DVertex*)mapped;

            _hw3dCheckComputeBuffer = CreateBuffer(4 * Hw3DWidth * Hw3DHeight * sizeof(uint),
                BufferUsageFlags.TransferDstBit | BufferUsageFlags.TransferSrcBit,
                MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, out _hw3dCheckComputeMemory);
            _hw3dCheckHwBuffer = CreateBuffer(4 * Hw3DWidth * Hw3DHeight * sizeof(uint),
                BufferUsageFlags.TransferDstBit | BufferUsageFlags.TransferSrcBit,
                MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, out _hw3dCheckHwMemory);
            void* checkCompute;
            void* checkHw;
            VulkanDevice.Check(_vulkan.Api.MapMemory(_vulkan.Device, _hw3dCheckComputeMemory, 0,
                (ulong)(4 * Hw3DWidth * Hw3DHeight * sizeof(uint)), 0, &checkCompute), "vkMapMemory(hw3d check compute)");
            VulkanDevice.Check(_vulkan.Api.MapMemory(_vulkan.Device, _hw3dCheckHwMemory, 0,
                (ulong)(4 * Hw3DWidth * Hw3DHeight * sizeof(uint)), 0, &checkHw), "vkMapMemory(hw3d check hw)");
            _hw3dCheckComputePtr = (nint)checkCompute;
            _hw3dCheckHwPtr = (nint)checkHw;

            // Descriptor set layouts & pool (SampledImage for integer Texture2D.Load).
            var sceneBindings = stackalloc DescriptorSetLayoutBinding[2];
            sceneBindings[0] = new DescriptorSetLayoutBinding
            {
                Binding = 0,
                DescriptorType = DescriptorType.SampledImage,
                DescriptorCount = 1,
                StageFlags = ShaderStageFlags.FragmentBit,
            };
            sceneBindings[1] = new DescriptorSetLayoutBinding
            {
                Binding = 1,
                DescriptorType = DescriptorType.UniformBuffer,
                DescriptorCount = 1,
                StageFlags = ShaderStageFlags.FragmentBit,
            };
            var sceneSetLayoutInfo = new DescriptorSetLayoutCreateInfo
            {
                SType = StructureType.DescriptorSetLayoutCreateInfo,
                BindingCount = 2,
                PBindings = sceneBindings,
            };
            VulkanDevice.Check(_vulkan.Api.CreateDescriptorSetLayout(_vulkan.Device, in sceneSetLayoutInfo, null, out _hw3dSetLayout), "vkCreateDescriptorSetLayout(hw3d)");

            var packBinding = new DescriptorSetLayoutBinding
            {
                Binding = 0,
                DescriptorType = DescriptorType.SampledImage,
                DescriptorCount = 1,
                StageFlags = ShaderStageFlags.FragmentBit,
            };
            var packSetLayoutInfo = new DescriptorSetLayoutCreateInfo
            {
                SType = StructureType.DescriptorSetLayoutCreateInfo,
                BindingCount = 1,
                PBindings = &packBinding,
            };
            VulkanDevice.Check(_vulkan.Api.CreateDescriptorSetLayout(_vulkan.Device, in packSetLayoutInfo, null, out _hw3dPackSetLayout), "vkCreateDescriptorSetLayout(hw3d pack)");

            var poolSizes = stackalloc DescriptorPoolSize[2];
            poolSizes[0] = new DescriptorPoolSize { Type = DescriptorType.SampledImage, DescriptorCount = 1 + Hw3DWindowCount };
            poolSizes[1] = new DescriptorPoolSize { Type = DescriptorType.UniformBuffer, DescriptorCount = 1 };
            var poolInfo = new DescriptorPoolCreateInfo
            {
                SType = StructureType.DescriptorPoolCreateInfo,
                MaxSets = 1 + Hw3DWindowCount,
                PoolSizeCount = 2,
                PPoolSizes = poolSizes,
            };
            VulkanDevice.Check(_vulkan.Api.CreateDescriptorPool(_vulkan.Device, in poolInfo, null, out _hw3dDescriptorPool), "vkCreateDescriptorPool(hw3d)");

            var setLayouts = stackalloc DescriptorSetLayout[1 + Hw3DWindowCount];
            setLayouts[0] = _hw3dSetLayout;
            for (int w = 0; w < Hw3DWindowCount; w++) setLayouts[1 + w] = _hw3dPackSetLayout;
            var allocSets = stackalloc DescriptorSet[1 + Hw3DWindowCount];
            var allocInfo = new DescriptorSetAllocateInfo
            {
                SType = StructureType.DescriptorSetAllocateInfo,
                DescriptorPool = _hw3dDescriptorPool,
                DescriptorSetCount = 1 + Hw3DWindowCount,
                PSetLayouts = setLayouts,
            };
            VulkanDevice.Check(_vulkan.Api.AllocateDescriptorSets(_vulkan.Device, in allocInfo, allocSets), "vkAllocateDescriptorSets(hw3d)");
            _hw3dSet = allocSets[0];
            for (int w = 0; w < Hw3DWindowCount; w++) _hw3dPackSets[w] = allocSets[1 + w];

            var atlasImageInfo = new DescriptorImageInfo
            {
                ImageView = _hw3dAtlasView,
                ImageLayout = ImageLayout.ShaderReadOnlyOptimal,
            };
            var uniformBufferInfo = new DescriptorBufferInfo
            {
                Buffer = _hw3dUniformBuffer,
                Offset = 0,
                Range = Hw3DUniformBytes,
            };
            var writes = stackalloc WriteDescriptorSet[2];
            writes[0] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _hw3dSet,
                DstBinding = 0,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.SampledImage,
                PImageInfo = &atlasImageInfo,
            };
            writes[1] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _hw3dSet,
                DstBinding = 1,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.UniformBuffer,
                PBufferInfo = &uniformBufferInfo,
            };
            _vulkan.Api.UpdateDescriptorSets(_vulkan.Device, 2, writes, 0, null);

            // Pipeline layouts.
            var pushRange = new PushConstantRange
            {
                StageFlags = ShaderStageFlags.FragmentBit,
                Offset = 0,
                Size = sizeof(uint),
            };
            DescriptorSetLayout sceneSetLayoutLocal = _hw3dSetLayout;
            var layoutInfo = new PipelineLayoutCreateInfo
            {
                SType = StructureType.PipelineLayoutCreateInfo,
                SetLayoutCount = 1,
                PSetLayouts = &sceneSetLayoutLocal,
                PushConstantRangeCount = 1,
                PPushConstantRanges = &pushRange,
            };
            VulkanDevice.Check(_vulkan.Api.CreatePipelineLayout(_vulkan.Device, in layoutInfo, null, out _hw3dLayout), "vkCreatePipelineLayout(hw3d)");

            DescriptorSetLayout packSetLayoutLocal = _hw3dPackSetLayout;
            var packLayoutInfo = new PipelineLayoutCreateInfo
            {
                SType = StructureType.PipelineLayoutCreateInfo,
                SetLayoutCount = 1,
                PSetLayouts = &packSetLayoutLocal,
            };
            VulkanDevice.Check(_vulkan.Api.CreatePipelineLayout(_vulkan.Device, in packLayoutInfo, null, out _hw3dPackLayout), "vkCreatePipelineLayout(hw3d pack)");

            // Pass 1 RenderPass & Framebuffer (outputs full [0,1] color -> ShaderReadOnlyOptimal).
            var colorAttachment = new AttachmentDescription
            {
                Format = Format.R8G8B8A8Unorm,
                Samples = SampleCountFlags.Count1Bit,
                LoadOp = AttachmentLoadOp.Clear,
                StoreOp = AttachmentStoreOp.Store,
                StencilLoadOp = AttachmentLoadOp.DontCare,
                StencilStoreOp = AttachmentStoreOp.DontCare,
                InitialLayout = ImageLayout.Undefined,
                FinalLayout = ImageLayout.ShaderReadOnlyOptimal,
            };
            var depthAttachment = new AttachmentDescription
            {
                Format = Format.D32Sfloat,
                Samples = SampleCountFlags.Count1Bit,
                LoadOp = AttachmentLoadOp.Clear,
                StoreOp = AttachmentStoreOp.DontCare,
                StencilLoadOp = AttachmentLoadOp.DontCare,
                StencilStoreOp = AttachmentStoreOp.DontCare,
                InitialLayout = ImageLayout.Undefined,
                FinalLayout = ImageLayout.DepthStencilAttachmentOptimal,
            };
            var attachments = stackalloc AttachmentDescription[2];
            attachments[0] = colorAttachment;
            attachments[1] = depthAttachment;
            var colorRef = new AttachmentReference { Attachment = 0, Layout = ImageLayout.ColorAttachmentOptimal };
            var depthRef = new AttachmentReference { Attachment = 1, Layout = ImageLayout.DepthStencilAttachmentOptimal };
            var subpass = new SubpassDescription
            {
                PipelineBindPoint = PipelineBindPoint.Graphics,
                ColorAttachmentCount = 1,
                PColorAttachments = &colorRef,
                PDepthStencilAttachment = &depthRef,
            };
            var deps = stackalloc SubpassDependency[2];
            deps[0] = new SubpassDependency
            {
                SrcSubpass = uint.MaxValue,
                DstSubpass = 0,
                SrcStageMask = PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.EarlyFragmentTestsBit | PipelineStageFlags.LateFragmentTestsBit,
                DstStageMask = PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.EarlyFragmentTestsBit | PipelineStageFlags.LateFragmentTestsBit,
                SrcAccessMask = AccessFlags.ShaderReadBit | AccessFlags.ColorAttachmentWriteBit | AccessFlags.DepthStencilAttachmentWriteBit,
                DstAccessMask = AccessFlags.ColorAttachmentWriteBit | AccessFlags.DepthStencilAttachmentReadBit | AccessFlags.DepthStencilAttachmentWriteBit,
            };
            deps[1] = new SubpassDependency
            {
                SrcSubpass = 0,
                DstSubpass = uint.MaxValue,
                SrcStageMask = PipelineStageFlags.ColorAttachmentOutputBit,
                DstStageMask = PipelineStageFlags.FragmentShaderBit,
                SrcAccessMask = AccessFlags.ColorAttachmentWriteBit,
                DstAccessMask = AccessFlags.ShaderReadBit,
            };
            var renderPassInfo = new RenderPassCreateInfo
            {
                SType = StructureType.RenderPassCreateInfo,
                AttachmentCount = 2,
                PAttachments = attachments,
                SubpassCount = 1,
                PSubpasses = &subpass,
                DependencyCount = 2,
                PDependencies = deps,
            };
            VulkanDevice.Check(_vulkan.Api.CreateRenderPass(_vulkan.Device, in renderPassInfo, null, out _hw3dRenderPass), "vkCreateRenderPass(hw3d)");

            // Pass 2 RenderPass & Framebuffer (packs [0,1] -> r6/255, g6/255, b6/255, a5/255 -> TransferSrcOptimal).
            var packColorAttachment = new AttachmentDescription
            {
                Format = Format.R8G8B8A8Unorm,
                Samples = SampleCountFlags.Count1Bit,
                LoadOp = AttachmentLoadOp.DontCare,
                StoreOp = AttachmentStoreOp.Store,
                StencilLoadOp = AttachmentLoadOp.DontCare,
                StencilStoreOp = AttachmentStoreOp.DontCare,
                InitialLayout = ImageLayout.Undefined,
                FinalLayout = ImageLayout.TransferSrcOptimal,
            };
            var packColorRef = new AttachmentReference { Attachment = 0, Layout = ImageLayout.ColorAttachmentOptimal };
            var packSubpass = new SubpassDescription
            {
                PipelineBindPoint = PipelineBindPoint.Graphics,
                ColorAttachmentCount = 1,
                PColorAttachments = &packColorRef,
            };
            var packDeps = stackalloc SubpassDependency[2];
            packDeps[0] = new SubpassDependency
            {
                SrcSubpass = uint.MaxValue,
                DstSubpass = 0,
                SrcStageMask = PipelineStageFlags.TransferBit | PipelineStageFlags.ColorAttachmentOutputBit,
                DstStageMask = PipelineStageFlags.ColorAttachmentOutputBit,
                SrcAccessMask = AccessFlags.TransferReadBit | AccessFlags.ColorAttachmentWriteBit,
                DstAccessMask = AccessFlags.ColorAttachmentWriteBit,
            };
            packDeps[1] = new SubpassDependency
            {
                SrcSubpass = 0,
                DstSubpass = uint.MaxValue,
                SrcStageMask = PipelineStageFlags.ColorAttachmentOutputBit,
                DstStageMask = PipelineStageFlags.TransferBit,
                SrcAccessMask = AccessFlags.ColorAttachmentWriteBit,
                DstAccessMask = AccessFlags.TransferReadBit,
            };
            var packRenderPassInfo = new RenderPassCreateInfo
            {
                SType = StructureType.RenderPassCreateInfo,
                AttachmentCount = 1,
                PAttachments = &packColorAttachment,
                SubpassCount = 1,
                PSubpasses = &packSubpass,
                DependencyCount = 2,
                PDependencies = packDeps,
            };
            VulkanDevice.Check(_vulkan.Api.CreateRenderPass(_vulkan.Device, in packRenderPassInfo, null, out _hw3dPackRenderPass), "vkCreateRenderPass(hw3d pack)");

            CreateHw3DTargets(Scale3D);
            UpdateHw3DPackDescriptor();

            // Graphics pipelines (all pure graphics — no image compute!).
            // NDS 默认深度测试为严格小于 (z < dst)，仅当 PolygonAttributes bit14 (DepthEqual) 置位时允许相等。
            long pipeStart = Stopwatch.GetTimestamp();
            _hw3dOpaque = CreateHw3DGraphicsPipeline("Hw3DVert", "Hw3DFrag", "opaque", blend: false, depthWrite: true, CompareOp.Less);
            _hw3dOpaqueNoWrite = CreateHw3DGraphicsPipeline("Hw3DVert", "Hw3DFrag", "opaque-no-write", blend: false, depthWrite: false, CompareOp.Less);
            _hw3dTranslucentNoWrite = CreateHw3DGraphicsPipeline("Hw3DVert", "Hw3DFrag", "translucent-no-write", blend: true, depthWrite: false, CompareOp.Less);
            _hw3dTranslucentWrite = CreateHw3DGraphicsPipeline("Hw3DVert", "Hw3DFrag", "translucent-write", blend: true, depthWrite: true, CompareOp.Less);
            _hw3dOpaqueEqual = CreateHw3DGraphicsPipeline("Hw3DVert", "Hw3DFrag", "opaque-equal", blend: false, depthWrite: true, CompareOp.LessOrEqual);
            _hw3dOpaqueNoWriteEqual = CreateHw3DGraphicsPipeline("Hw3DVert", "Hw3DFrag", "opaque-no-write-equal", blend: false, depthWrite: false, CompareOp.LessOrEqual);
            _hw3dTranslucentNoWriteEqual = CreateHw3DGraphicsPipeline("Hw3DVert", "Hw3DFrag", "translucent-no-write-equal", blend: true, depthWrite: false, CompareOp.LessOrEqual);
            _hw3dTranslucentWriteEqual = CreateHw3DGraphicsPipeline("Hw3DVert", "Hw3DFrag", "translucent-write-equal", blend: true, depthWrite: true, CompareOp.LessOrEqual);
            _hw3dPackPipeline = CreateHw3DPackGraphicsPipeline();
            Log($"Hw3D Stage2 graphics pipelines create: {(Stopwatch.GetTimestamp() - pipeStart) * 1000.0 / Stopwatch.Frequency:F1} ms (9 pipelines, atlas={Hw3DAtlasSize}x{Hw3DAtlasSize})");

            _hw3dAvailable = true;
            Log($"Hw3D resources ready: {Hw3DVertexCapacity} vertices ({Hw3DVertexBytes}B), output {_hw3dTargetWidth}x{_hw3dTargetHeight} ({_hw3dScale}x), create {(Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency:F1} ms");
        }
        catch (Exception e)
        {
            _hw3dAvailable = false;
            Log($"Hw3D init failed (fallback to compute 3D): {e.Message}");
        }
    }

    private void CreateHw3DImage(uint width, uint height, Format format, ImageUsageFlags usage, ImageAspectFlags aspect,
        out Image image, out DeviceMemory memory, out ImageView view)
    {
        var imageInfo = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = format,
            Extent = new Extent3D(width, height, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = usage,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined,
        };
        VulkanDevice.Check(_vulkan.Api.CreateImage(_vulkan.Device, in imageInfo, null, out image), "vkCreateImage(hw3d)");
        _vulkan.Api.GetImageMemoryRequirements(_vulkan.Device, image, out var requirements);
        var alloc = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = requirements.Size,
            MemoryTypeIndex = _vulkan.FindMemoryType(requirements.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit),
        };
        VulkanDevice.Check(_vulkan.Api.AllocateMemory(_vulkan.Device, in alloc, null, out memory), "vkAllocateMemory(hw3d image)");
        VulkanDevice.Check(_vulkan.Api.BindImageMemory(_vulkan.Device, image, memory, 0), "vkBindImageMemory(hw3d)");
        var viewInfo = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = image,
            ViewType = ImageViewType.Type2D,
            Format = format,
            SubresourceRange = new ImageSubresourceRange(aspect, 0, 1, 0, 1),
        };
        VulkanDevice.Check(_vulkan.Api.CreateImageView(_vulkan.Device, in viewInfo, null, out view), "vkCreateImageView(hw3d)");
    }

    private ShaderModule LoadHw3DShaderModule(string entry)
    {
        using var stream = typeof(FrameRenderer).Assembly.GetManifestResourceStream($"{entry}.spv")
            ?? throw new InvalidOperationException($"Missing embedded shader resource: {entry}.spv");
        byte[] code = new byte[stream.Length];
        stream.ReadExactly(code);
        fixed (byte* codePointer = code)
        {
            var info = new ShaderModuleCreateInfo
            {
                SType = StructureType.ShaderModuleCreateInfo,
                CodeSize = (nuint)code.Length,
                PCode = (uint*)codePointer,
            };
            VulkanDevice.Check(_vulkan.Api.CreateShaderModule(_vulkan.Device, in info, null, out var module), $"vkCreateShaderModule({entry})");
            return module;
        }
    }

    private Pipeline CreateHw3DGraphicsPipeline(string vertEntry, string fragEntry, string label, bool blend, bool depthWrite, CompareOp depthCompareOp)
    {
        var vert = LoadHw3DShaderModule(vertEntry);
        var frag = LoadHw3DShaderModule(fragEntry);
        try
        {
            var binding = new VertexInputBindingDescription
            {
                Binding = 0,
                Stride = Hw3DVertexBytes,
                InputRate = VertexInputRate.Vertex,
            };
            var attributes = stackalloc VertexInputAttributeDescription[6];
            attributes[0] = new VertexInputAttributeDescription { Location = 0, Binding = 0, Format = Format.R32G32Sfloat, Offset = 0 };
            attributes[1] = new VertexInputAttributeDescription { Location = 1, Binding = 0, Format = Format.R32Sfloat, Offset = 8 };
            attributes[2] = new VertexInputAttributeDescription { Location = 2, Binding = 0, Format = Format.R32Sfloat, Offset = 12 };
            attributes[3] = new VertexInputAttributeDescription { Location = 3, Binding = 0, Format = Format.R32G32B32A32Sfloat, Offset = 16 };
            attributes[4] = new VertexInputAttributeDescription { Location = 4, Binding = 0, Format = Format.R32G32Sfloat, Offset = 32 };
            attributes[5] = new VertexInputAttributeDescription { Location = 5, Binding = 0, Format = Format.R32G32B32A32Uint, Offset = 40 };
            var vertexInput = new PipelineVertexInputStateCreateInfo
            {
                SType = StructureType.PipelineVertexInputStateCreateInfo,
                VertexBindingDescriptionCount = 1,
                PVertexBindingDescriptions = &binding,
                VertexAttributeDescriptionCount = 6,
                PVertexAttributeDescriptions = attributes,
            };
            var inputAssembly = new PipelineInputAssemblyStateCreateInfo
            {
                SType = StructureType.PipelineInputAssemblyStateCreateInfo,
                Topology = PrimitiveTopology.TriangleList,
                PrimitiveRestartEnable = false,
            };
            var viewport = new Viewport
            {
                X = 0, Y = 0, Width = Hw3DWidth, Height = Hw3DHeight,
                MinDepth = 0, MaxDepth = 1,
            };
            var scissor = new Rect2D { Offset = new Offset2D(0, 0), Extent = new Extent2D(Hw3DWidth, Hw3DHeight) };
            var viewportState = new PipelineViewportStateCreateInfo
            {
                SType = StructureType.PipelineViewportStateCreateInfo,
                ViewportCount = 1,
                PViewports = &viewport,
                ScissorCount = 1,
                PScissors = &scissor,
            };
            var rasterization = new PipelineRasterizationStateCreateInfo
            {
                SType = StructureType.PipelineRasterizationStateCreateInfo,
                PolygonMode = PolygonMode.Fill,
                CullMode = CullModeFlags.None,
                FrontFace = FrontFace.Clockwise,
                LineWidth = 1,
            };
            var multisample = new PipelineMultisampleStateCreateInfo
            {
                SType = StructureType.PipelineMultisampleStateCreateInfo,
                RasterizationSamples = SampleCountFlags.Count1Bit,
            };
            var depthStencil = new PipelineDepthStencilStateCreateInfo
            {
                SType = StructureType.PipelineDepthStencilStateCreateInfo,
                DepthTestEnable = true,
                DepthWriteEnable = depthWrite,
                DepthCompareOp = depthCompareOp,
                MinDepthBounds = 0,
                MaxDepthBounds = 1,
            };
            var blendAttachment = new PipelineColorBlendAttachmentState
            {
                BlendEnable = blend,
                SrcColorBlendFactor = BlendFactor.SrcAlpha,
                DstColorBlendFactor = BlendFactor.OneMinusSrcAlpha,
                ColorBlendOp = BlendOp.Add,
                SrcAlphaBlendFactor = BlendFactor.One,
                DstAlphaBlendFactor = BlendFactor.One,
                AlphaBlendOp = BlendOp.Max,
                ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit | ColorComponentFlags.BBit | ColorComponentFlags.ABit,
            };
            var colorBlend = new PipelineColorBlendStateCreateInfo
            {
                SType = StructureType.PipelineColorBlendStateCreateInfo,
                AttachmentCount = 1,
                PAttachments = &blendAttachment,
            };
            fixed (byte* main = "main\0"u8)
            {
                var stages = stackalloc PipelineShaderStageCreateInfo[2];
                stages[0] = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.VertexBit,
                    Module = vert,
                    PName = main,
                };
                stages[1] = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.FragmentBit,
                    Module = frag,
                    PName = main,
                };
                var dynamicStates = stackalloc DynamicState[2];
                dynamicStates[0] = DynamicState.Viewport;
                dynamicStates[1] = DynamicState.Scissor;
                var dynamicStateInfo = new PipelineDynamicStateCreateInfo
                {
                    SType = StructureType.PipelineDynamicStateCreateInfo,
                    DynamicStateCount = 2,
                    PDynamicStates = dynamicStates,
                };
                var pipelineInfo = new GraphicsPipelineCreateInfo
                {
                    SType = StructureType.GraphicsPipelineCreateInfo,
                    StageCount = 2,
                    PStages = stages,
                    PVertexInputState = &vertexInput,
                    PInputAssemblyState = &inputAssembly,
                    PViewportState = &viewportState,
                    PRasterizationState = &rasterization,
                    PMultisampleState = &multisample,
                    PDepthStencilState = &depthStencil,
                    PColorBlendState = &colorBlend,
                    PDynamicState = &dynamicStateInfo,
                    Layout = _hw3dLayout,
                    RenderPass = _hw3dRenderPass,
                    Subpass = 0,
                };
                var result = _vulkan.Api.CreateGraphicsPipelines(_vulkan.Device, _pipelineCache, 1, in pipelineInfo, null, out var pipeline);
                if (result != Result.Success)
                {
                    throw new InvalidOperationException($"vkCreateGraphicsPipelines failed for Hw3D {label}: {result}");
                }

                return pipeline;
            }
        }
        finally
        {
            _vulkan.Api.DestroyShaderModule(_vulkan.Device, vert, null);
            _vulkan.Api.DestroyShaderModule(_vulkan.Device, frag, null);
        }
    }

    private Pipeline CreateHw3DPackGraphicsPipeline()
    {
        var vert = LoadHw3DShaderModule("Hw3DPackVert");
        var frag = LoadHw3DShaderModule("Hw3DPackFrag");
        try
        {
            var vertexInput = new PipelineVertexInputStateCreateInfo
            {
                SType = StructureType.PipelineVertexInputStateCreateInfo,
            };
            var inputAssembly = new PipelineInputAssemblyStateCreateInfo
            {
                SType = StructureType.PipelineInputAssemblyStateCreateInfo,
                Topology = PrimitiveTopology.TriangleList,
                PrimitiveRestartEnable = false,
            };
            var viewport = new Viewport
            {
                X = 0, Y = 0, Width = Hw3DWidth, Height = Hw3DHeight,
                MinDepth = 0, MaxDepth = 1,
            };
            var scissor = new Rect2D { Offset = new Offset2D(0, 0), Extent = new Extent2D(Hw3DWidth, Hw3DHeight) };
            var viewportState = new PipelineViewportStateCreateInfo
            {
                SType = StructureType.PipelineViewportStateCreateInfo,
                ViewportCount = 1,
                PViewports = &viewport,
                ScissorCount = 1,
                PScissors = &scissor,
            };
            var rasterization = new PipelineRasterizationStateCreateInfo
            {
                SType = StructureType.PipelineRasterizationStateCreateInfo,
                PolygonMode = PolygonMode.Fill,
                CullMode = CullModeFlags.None,
                FrontFace = FrontFace.Clockwise,
                LineWidth = 1,
            };
            var multisample = new PipelineMultisampleStateCreateInfo
            {
                SType = StructureType.PipelineMultisampleStateCreateInfo,
                RasterizationSamples = SampleCountFlags.Count1Bit,
            };
            var depthStencil = new PipelineDepthStencilStateCreateInfo
            {
                SType = StructureType.PipelineDepthStencilStateCreateInfo,
                DepthTestEnable = false,
                DepthWriteEnable = false,
            };
            var blendAttachment = new PipelineColorBlendAttachmentState
            {
                BlendEnable = false,
                ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit | ColorComponentFlags.BBit | ColorComponentFlags.ABit,
            };
            var colorBlend = new PipelineColorBlendStateCreateInfo
            {
                SType = StructureType.PipelineColorBlendStateCreateInfo,
                AttachmentCount = 1,
                PAttachments = &blendAttachment,
            };
            fixed (byte* main = "main\0"u8)
            {
                var stages = stackalloc PipelineShaderStageCreateInfo[2];
                stages[0] = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.VertexBit,
                    Module = vert,
                    PName = main,
                };
                stages[1] = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.FragmentBit,
                    Module = frag,
                    PName = main,
                };
                var dynamicStates = stackalloc DynamicState[2];
                dynamicStates[0] = DynamicState.Viewport;
                dynamicStates[1] = DynamicState.Scissor;
                var dynamicStateInfo = new PipelineDynamicStateCreateInfo
                {
                    SType = StructureType.PipelineDynamicStateCreateInfo,
                    DynamicStateCount = 2,
                    PDynamicStates = dynamicStates,
                };
                var pipelineInfo = new GraphicsPipelineCreateInfo
                {
                    SType = StructureType.GraphicsPipelineCreateInfo,
                    StageCount = 2,
                    PStages = stages,
                    PVertexInputState = &vertexInput,
                    PInputAssemblyState = &inputAssembly,
                    PViewportState = &viewportState,
                    PRasterizationState = &rasterization,
                    PMultisampleState = &multisample,
                    PDepthStencilState = &depthStencil,
                    PColorBlendState = &colorBlend,
                    PDynamicState = &dynamicStateInfo,
                    Layout = _hw3dPackLayout,
                    RenderPass = _hw3dPackRenderPass,
                    Subpass = 0,
                };
                var result = _vulkan.Api.CreateGraphicsPipelines(_vulkan.Device, _pipelineCache, 1, in pipelineInfo, null, out var pipeline);
                if (result != Result.Success)
                {
                    throw new InvalidOperationException($"vkCreateGraphicsPipelines failed for Hw3DPack: {result}");
                }

                return pipeline;
            }
        }
        finally
        {
            _vulkan.Api.DestroyShaderModule(_vulkan.Device, vert, null);
            _vulkan.Api.DestroyShaderModule(_vulkan.Device, frag, null);
        }
    }

    private void CreateHw3DTargets(int scale3D)
    {
        _hw3dScale = Math.Clamp(scale3D, 1, 4);
        _hw3dTargetWidth = (uint)(Hw3DWidth * _hw3dScale);
        _hw3dTargetHeight = (uint)(Hw3DHeight * _hw3dScale);

        var views = stackalloc ImageView[2];
        for (int w = 0; w < Hw3DWindowCount; w++)
        {
            CreateHw3DImage(_hw3dTargetWidth, _hw3dTargetHeight, Format.R8G8B8A8Unorm,
                ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.SampledBit,
                ImageAspectFlags.ColorBit, out _hw3dColor[w], out _hw3dColorMemory[w], out _hw3dColorView[w]);
            CreateHw3DImage(_hw3dTargetWidth, _hw3dTargetHeight, Format.D32Sfloat,
                ImageUsageFlags.DepthStencilAttachmentBit,
                ImageAspectFlags.DepthBit, out _hw3dDepth[w], out _hw3dDepthMemory[w], out _hw3dDepthView[w]);
            CreateHw3DImage(_hw3dTargetWidth, _hw3dTargetHeight, Format.R8G8B8A8Unorm,
                ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.TransferSrcBit,
                ImageAspectFlags.ColorBit, out _hw3dPacked[w], out _hw3dPackedMemory[w], out _hw3dPackedView[w]);

            views[0] = _hw3dColorView[w];
            views[1] = _hw3dDepthView[w];
            var framebufferInfo = new FramebufferCreateInfo
            {
                SType = StructureType.FramebufferCreateInfo,
                RenderPass = _hw3dRenderPass,
                AttachmentCount = 2,
                PAttachments = views,
                Width = _hw3dTargetWidth,
                Height = _hw3dTargetHeight,
                Layers = 1,
            };
            VulkanDevice.Check(_vulkan.Api.CreateFramebuffer(_vulkan.Device, in framebufferInfo, null, out _hw3dFramebuffer[w]), "vkCreateFramebuffer(hw3d)");

            ImageView packedViewLocal = _hw3dPackedView[w];
            var packFbInfo = new FramebufferCreateInfo
            {
                SType = StructureType.FramebufferCreateInfo,
                RenderPass = _hw3dPackRenderPass,
                AttachmentCount = 1,
                PAttachments = &packedViewLocal,
                Width = _hw3dTargetWidth,
                Height = _hw3dTargetHeight,
                Layers = 1,
            };
            VulkanDevice.Check(_vulkan.Api.CreateFramebuffer(_vulkan.Device, in packFbInfo, null, out _hw3dPackFramebuffer[w]), "vkCreateFramebuffer(hw3d pack)");
        }
    }

    private void UpdateHw3DPackDescriptor()
    {
        for (int w = 0; w < Hw3DWindowCount; w++)
        {
            var colorImageInfo = new DescriptorImageInfo
            {
                ImageView = _hw3dColorView[w],
                ImageLayout = ImageLayout.ShaderReadOnlyOptimal,
            };
            var write = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _hw3dPackSets[w],
                DstBinding = 0,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.SampledImage,
                PImageInfo = &colorImageInfo,
            };
            _vulkan.Api.UpdateDescriptorSets(_vulkan.Device, 1, &write, 0, null);
        }
    }

    private void DestroyHw3DTargets()
    {
        for (int w = 0; w < Hw3DWindowCount; w++)
        {
            if (_hw3dFramebuffer[w].Handle != 0) { _vulkan.Api.DestroyFramebuffer(_vulkan.Device, _hw3dFramebuffer[w], null); _hw3dFramebuffer[w] = default; }
            if (_hw3dPackFramebuffer[w].Handle != 0) { _vulkan.Api.DestroyFramebuffer(_vulkan.Device, _hw3dPackFramebuffer[w], null); _hw3dPackFramebuffer[w] = default; }
            if (_hw3dColorView[w].Handle != 0) { _vulkan.Api.DestroyImageView(_vulkan.Device, _hw3dColorView[w], null); _hw3dColorView[w] = default; }
            if (_hw3dDepthView[w].Handle != 0) { _vulkan.Api.DestroyImageView(_vulkan.Device, _hw3dDepthView[w], null); _hw3dDepthView[w] = default; }
            if (_hw3dPackedView[w].Handle != 0) { _vulkan.Api.DestroyImageView(_vulkan.Device, _hw3dPackedView[w], null); _hw3dPackedView[w] = default; }
            if (_hw3dColor[w].Handle != 0) { _vulkan.Api.DestroyImage(_vulkan.Device, _hw3dColor[w], null); _hw3dColor[w] = default; }
            if (_hw3dDepth[w].Handle != 0) { _vulkan.Api.DestroyImage(_vulkan.Device, _hw3dDepth[w], null); _hw3dDepth[w] = default; }
            if (_hw3dPacked[w].Handle != 0) { _vulkan.Api.DestroyImage(_vulkan.Device, _hw3dPacked[w], null); _hw3dPacked[w] = default; }
            if (_hw3dColorMemory[w].Handle != 0) { _vulkan.Api.FreeMemory(_vulkan.Device, _hw3dColorMemory[w], null); _hw3dColorMemory[w] = default; }
            if (_hw3dDepthMemory[w].Handle != 0) { _vulkan.Api.FreeMemory(_vulkan.Device, _hw3dDepthMemory[w], null); _hw3dDepthMemory[w] = default; }
            if (_hw3dPackedMemory[w].Handle != 0) { _vulkan.Api.FreeMemory(_vulkan.Device, _hw3dPackedMemory[w], null); _hw3dPackedMemory[w] = default; }
        }
    }

    private void RecreateHw3DTargets(int scale3D)
    {
        if (!_hw3dAvailable || scale3D == _hw3dScale || scale3D < 1 || scale3D > 4)
        {
            return;
        }

        DestroyHw3DTargets();
        CreateHw3DTargets(scale3D);
        UpdateHw3DPackDescriptor();
        _hw3dDirectColorValid = false;
        UpdateHwCompositeHw3DDescriptors();
        Log($"Hw3D targets resized -> {_hw3dTargetWidth}x{_hw3dTargetHeight} ({_hw3dScale}x)");
    }

    private void DestroyHw3DResources()
    {
        if (!_hw3dAvailable)
        {
            return;
        }

        if (_hw3dVertexMemory.Handle != 0) _vulkan.Api.UnmapMemory(_vulkan.Device, _hw3dVertexMemory);
        if (_hw3dUniformMemory.Handle != 0) _vulkan.Api.UnmapMemory(_vulkan.Device, _hw3dUniformMemory);
        if (_hw3dAtlasStagingMemory.Handle != 0) _vulkan.Api.UnmapMemory(_vulkan.Device, _hw3dAtlasStagingMemory);
        if (_hw3dCheckComputeMemory.Handle != 0) _vulkan.Api.UnmapMemory(_vulkan.Device, _hw3dCheckComputeMemory);
        if (_hw3dCheckHwMemory.Handle != 0) _vulkan.Api.UnmapMemory(_vulkan.Device, _hw3dCheckHwMemory);

        if (_hw3dCheckComputeBuffer.Handle != 0) _vulkan.Api.DestroyBuffer(_vulkan.Device, _hw3dCheckComputeBuffer, null);
        if (_hw3dCheckHwBuffer.Handle != 0) _vulkan.Api.DestroyBuffer(_vulkan.Device, _hw3dCheckHwBuffer, null);
        if (_hw3dCheckComputeMemory.Handle != 0) _vulkan.Api.FreeMemory(_vulkan.Device, _hw3dCheckComputeMemory, null);
        if (_hw3dCheckHwMemory.Handle != 0) _vulkan.Api.FreeMemory(_vulkan.Device, _hw3dCheckHwMemory, null);

        if (_hw3dVertexBuffer.Handle != 0) _vulkan.Api.DestroyBuffer(_vulkan.Device, _hw3dVertexBuffer, null);
        if (_hw3dVertexMemory.Handle != 0) _vulkan.Api.FreeMemory(_vulkan.Device, _hw3dVertexMemory, null);
        if (_hw3dUniformBuffer.Handle != 0) _vulkan.Api.DestroyBuffer(_vulkan.Device, _hw3dUniformBuffer, null);
        if (_hw3dUniformMemory.Handle != 0) _vulkan.Api.FreeMemory(_vulkan.Device, _hw3dUniformMemory, null);
        if (_hw3dAtlasStagingBuffer.Handle != 0) _vulkan.Api.DestroyBuffer(_vulkan.Device, _hw3dAtlasStagingBuffer, null);
        if (_hw3dAtlasStagingMemory.Handle != 0) _vulkan.Api.FreeMemory(_vulkan.Device, _hw3dAtlasStagingMemory, null);

        if (_hw3dOpaque.Handle != 0) _vulkan.Api.DestroyPipeline(_vulkan.Device, _hw3dOpaque, null);
        if (_hw3dOpaqueNoWrite.Handle != 0) _vulkan.Api.DestroyPipeline(_vulkan.Device, _hw3dOpaqueNoWrite, null);
        if (_hw3dTranslucentNoWrite.Handle != 0) _vulkan.Api.DestroyPipeline(_vulkan.Device, _hw3dTranslucentNoWrite, null);
        if (_hw3dTranslucentWrite.Handle != 0) _vulkan.Api.DestroyPipeline(_vulkan.Device, _hw3dTranslucentWrite, null);
        if (_hw3dOpaqueEqual.Handle != 0) _vulkan.Api.DestroyPipeline(_vulkan.Device, _hw3dOpaqueEqual, null);
        if (_hw3dOpaqueNoWriteEqual.Handle != 0) _vulkan.Api.DestroyPipeline(_vulkan.Device, _hw3dOpaqueNoWriteEqual, null);
        if (_hw3dTranslucentNoWriteEqual.Handle != 0) _vulkan.Api.DestroyPipeline(_vulkan.Device, _hw3dTranslucentNoWriteEqual, null);
        if (_hw3dTranslucentWriteEqual.Handle != 0) _vulkan.Api.DestroyPipeline(_vulkan.Device, _hw3dTranslucentWriteEqual, null);
        if (_hw3dPackPipeline.Handle != 0) _vulkan.Api.DestroyPipeline(_vulkan.Device, _hw3dPackPipeline, null);

        DestroyHw3DTargets();
        if (_hw3dRenderPass.Handle != 0) _vulkan.Api.DestroyRenderPass(_vulkan.Device, _hw3dRenderPass, null);
        if (_hw3dPackRenderPass.Handle != 0) _vulkan.Api.DestroyRenderPass(_vulkan.Device, _hw3dPackRenderPass, null);

        if (_hw3dAtlasView.Handle != 0) _vulkan.Api.DestroyImageView(_vulkan.Device, _hw3dAtlasView, null);
        if (_hw3dAtlas.Handle != 0) _vulkan.Api.DestroyImage(_vulkan.Device, _hw3dAtlas, null);
        if (_hw3dAtlasMemory.Handle != 0) _vulkan.Api.FreeMemory(_vulkan.Device, _hw3dAtlasMemory, null);

        if (_hw3dLayout.Handle != 0) _vulkan.Api.DestroyPipelineLayout(_vulkan.Device, _hw3dLayout, null);
        if (_hw3dPackLayout.Handle != 0) _vulkan.Api.DestroyPipelineLayout(_vulkan.Device, _hw3dPackLayout, null);
        if (_hw3dDescriptorPool.Handle != 0) _vulkan.Api.DestroyDescriptorPool(_vulkan.Device, _hw3dDescriptorPool, null);
        if (_hw3dSetLayout.Handle != 0) _vulkan.Api.DestroyDescriptorSetLayout(_vulkan.Device, _hw3dSetLayout, null);
        if (_hw3dPackSetLayout.Handle != 0) _vulkan.Api.DestroyDescriptorSetLayout(_vulkan.Device, _hw3dPackSetLayout, null);

        _hw3dAvailable = false;
    }

    private bool CanUseHw3D(DrawParameters parameters, bool force = false)
    {
        if (!_hw3dAvailable || (!Hw3DEnabled && !force) || Scale3D < 1 || Scale3D > 4 ||
            (DebugFlags & 16u) != 0 || (DebugSkipMask & 96) != 0)
        {
            return false;
        }

        // Hw3D 暂未实现 RearPlaneBitmap（DISP3DCNT bit14）；正常渲染自动回退 Compute，hw3dcheck(force) 保留运行以便诊断。
        if (!force && _renderFrame.Length >= RenderingOffset + sizeof(uint) &&
            (ReadFrameU32(RenderingOffset) & (1u << 14)) != 0)
        {
            return false;
        }

        return true;
    }

    // ---- NDS VRAM Texture & Palette reading (exact Common.slang / Rasterize.slang line-0 semantics) ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte ReadFrameU8(int offset) => _renderFrame[offset];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ushort ReadFrameU16(int offset) => MemoryMarshal.Read<ushort>(_renderFrame.AsSpan(offset));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ReadFrameU32(int offset) => MemoryMarshal.Read<uint>(_renderFrame.AsSpan(offset));

    private void PrepareHw3DVramMaps()
    {
        // Line 0 VRAMCNT is at word 66..68 (byte offset 264..272).
        for (int b = 0; b < 9; b++)
        {
            _hw3dLine0VramCnt[b] = _renderFrame[66 * sizeof(uint) + b];
        }

        uint layout0 = ReadFrameU32(LayoutOfLineOffset);
        _hw3dLine0LayoutOffset = LayoutsOffset + (int)(layout0 * LayoutSize);
        _hw3dCopiesByteOffset = (int)(ReadFrameU32(CopiesStartOffset) * sizeof(uint));

        Array.Fill(_hw3dTexKbOffsets, -1);
        Array.Fill(_hw3dPalKbOffsets, -1);

        // Area Texture (512KB): Banks A..D (0..3) with enable(0x80) and mst==3 (Bank A/B mask=3, Bank C/D mask=7).
        for (int bank = 0; bank < 4; bank++)
        {
            byte control = _hw3dLine0VramCnt[bank];
            int mstMask = bank <= 1 ? 3 : 7;
            if ((control & 0x80) == 0 || (control & mstMask) != 3)
            {
                continue;
            }

            int startKb = ((control >> 3) & 3) * 128;
            int bankBaseKb = (int)(Hw3DBankOffsets[bank] >> 10);
            for (int kb = 0; kb < 128; kb++)
            {
                int slot = startKb + kb;
                if (_hw3dTexKbOffsets[slot] == -1)
                {
                    ushort copy = ReadFrameU16(_hw3dLine0LayoutOffset + (bankBaseKb + kb) * 2);
                    _hw3dTexKbOffsets[slot] = _hw3dCopiesByteOffset + (copy << 10);
                }
                else
                {
                    _hw3dTexKbOffsets[slot] = -2; // multiple overlapping banks
                }
            }
        }

        // Area TexturePalette (128KB): Bank E (4, 64KB at 0) and Banks F/G (5/6, 16KB).
        for (int bank = 4; bank <= 6; bank++)
        {
            byte control = _hw3dLine0VramCnt[bank];
            if ((control & 0x80) == 0 || (control & 7) != 3)
            {
                continue;
            }

            int startKb;
            int sizeKb;
            if (bank == 4)
            {
                startKb = 0;
                sizeKb = 64;
            }
            else
            {
                int offset = (control >> 3) & 3;
                startKb = ((offset & 1) + (offset >> 1) * 4) * 16;
                sizeKb = 16;
            }

            int bankBaseKb = (int)(Hw3DBankOffsets[bank] >> 10);
            for (int kb = 0; kb < sizeKb; kb++)
            {
                int slot = startKb + kb;
                if (slot >= 128) break;
                if (_hw3dPalKbOffsets[slot] == -1)
                {
                    ushort copy = ReadFrameU16(_hw3dLine0LayoutOffset + (bankBaseKb + kb) * 2);
                    _hw3dPalKbOffsets[slot] = _hw3dCopiesByteOffset + (copy << 10);
                }
                else
                {
                    _hw3dPalKbOffsets[slot] = -2;
                }
            }
        }
    }

    private uint ReadOverlappedTexWord(uint address)
    {
        uint value = 0;
        for (int bank = 0; bank < 4; bank++)
        {
            byte control = _hw3dLine0VramCnt[bank];
            int mstMask = bank <= 1 ? 3 : 7;
            if ((control & 0x80) == 0 || (control & mstMask) != 3) continue;
            uint start = (uint)(((control >> 3) & 3) * 0x20000);
            if (address - start < Hw3DBankSizes[bank])
            {
                uint vramAddr = Hw3DBankOffsets[bank] + ((address - start) & ~3u);
                int kb = (int)(vramAddr >> 10);
                ushort copy = ReadFrameU16(_hw3dLine0LayoutOffset + kb * 2);
                value |= ReadFrameU32(_hw3dCopiesByteOffset + (copy << 10) + (int)(vramAddr & 0x3FCu));
            }
        }
        return value;
    }

    private uint ReadOverlappedPalWord(uint address)
    {
        uint value = 0;
        for (int bank = 4; bank <= 6; bank++)
        {
            byte control = _hw3dLine0VramCnt[bank];
            if ((control & 0x80) == 0 || (control & 7) != 3) continue;
            uint start = bank == 4 ? 0u : (uint)(0x4000 * ((((control >> 3) & 3) & 1) + (((control >> 3) & 3) >> 1) * 4));
            if (address - start < Hw3DBankSizes[bank])
            {
                uint vramAddr = Hw3DBankOffsets[bank] + ((address - start) & ~3u);
                int kb = (int)(vramAddr >> 10);
                ushort copy = ReadFrameU16(_hw3dLine0LayoutOffset + kb * 2);
                value |= ReadFrameU32(_hw3dCopiesByteOffset + (copy << 10) + (int)(vramAddr & 0x3FCu));
            }
        }
        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte ReadTexByte(uint address)
    {
        address &= 0x7FFFFu;
        int baseOff = _hw3dTexKbOffsets[address >> 10];
        if (baseOff >= 0) return _renderFrame[baseOff + (int)(address & 0x3FFu)];
        if (baseOff == -1) return 0;
        return (byte)(ReadOverlappedTexWord(address) >> (int)((address & 3u) * 8));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ushort ReadTexHalf(uint address)
    {
        address &= 0x7FFFEu;
        int baseOff = _hw3dTexKbOffsets[address >> 10];
        if (baseOff >= 0) return ReadFrameU16(baseOff + (int)(address & 0x3FEu));
        if (baseOff == -1) return 0;
        return (ushort)(ReadOverlappedTexWord(address) >> (int)((address & 2u) * 8));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ushort ReadPalHalf(uint address)
    {
        address &= 0x1FFFEu;
        int baseOff = _hw3dPalKbOffsets[address >> 10];
        if (baseOff >= 0) return ReadFrameU16(baseOff + (int)(address & 0x3FEu));
        if (baseOff == -1) return 0;
        return (ushort)(ReadOverlappedPalWord(address) >> (int)((address & 2u) * 8));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Expand5To6(uint c5) => c5 == 0u ? 0u : (c5 * 2u + 1u);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ExpandBgr555ToRgb6(uint bgr555)
    {
        return Expand5To6(bgr555 & 0x1Fu)
            | (Expand5To6((bgr555 >> 5) & 0x1Fu) << 8)
            | (Expand5To6((bgr555 >> 10) & 0x1Fu) << 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint PackAtlasTexel(uint bgr555, uint alpha5)
    {
        return Expand5To6(bgr555 & 0x1Fu)
            | (Expand5To6((bgr555 >> 5) & 0x1Fu) << 8)
            | (Expand5To6((bgr555 >> 10) & 0x1Fu) << 16)
            | ((alpha5 & 0x1Fu) << 24);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint MixBgr555(uint color0, uint color1, uint w0, uint w1, int shift)
    {
        uint red = ((color0 & 0x001Fu) * w0 + (color1 & 0x001Fu) * w1) >> shift;
        uint green = (((color0 & 0x03E0u) * w0 + (color1 & 0x03E0u) * w1) >> shift) & 0x03E0u;
        uint blue = (((color0 & 0x7C00u) * w0 + (color1 & 0x7C00u) * w1) >> shift) & 0x7C00u;
        return red | green | blue;
    }

    private ulong ComputeTextureContentHash(uint texParam, uint paletteBase, int fmt, int width, int height)
    {
        const ulong FnvOffset = 14695981039346656037UL;
        const ulong FnvPrime = 1099511628211UL;
        ulong hash = FnvOffset;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ulong Mix64(ulong h, ulong v) => (h ^ v) * FnvPrime;

        hash = Mix64(hash, texParam & 0x3FF0FFFFu);
        hash = Mix64(hash, paletteBase);

        uint address = (texParam & 0xFFFFu) << 3;
        int texels = width * height;
        int texBytes = fmt switch
        {
            2 => texels >> 2,
            3 => texels >> 1,
            5 => texels >> 2,
            7 => texels << 1,
            _ => texels,
        };

        // Hash raw texture VRAM bytes in 4-byte steps where aligned.
        int i = 0;
        while (i + 4 <= texBytes)
        {
            uint addr = (address + (uint)i) & 0x7FFFFu;
            int baseOff = _hw3dTexKbOffsets[addr >> 10];
            uint word = baseOff >= 0 && (addr & 0x3FCu) <= 0x3FCu
                ? ReadFrameU32(baseOff + (int)(addr & 0x3FCu))
                : (uint)(ReadTexByte(addr) | (ReadTexByte(addr + 1) << 8) | (ReadTexByte(addr + 2) << 16) | (ReadTexByte(addr + 3) << 24));
            hash = Mix64(hash, word);
            i += 4;
        }
        while (i < texBytes)
        {
            hash = Mix64(hash, ReadTexByte(address + (uint)i));
            i++;
        }

        // Hash palette bytes.
        if (fmt == 5)
        {
            int blocks = texels >> 4;
            for (int b = 0; b < blocks; b++)
            {
                uint blockAddr = (address + (uint)(b << 2)) & 0x7FFFFu;
                uint slot1 = 0x20000u + ((blockAddr & 0x1FFFCu) >> 1) + (blockAddr >= 0x40000u ? 0x10000u : 0u);
                ushort palInfo = ReadTexHalf(slot1);
                uint palAddr = (paletteBase << 4) + ((uint)(palInfo & 0x3FFF) << 2);
                ulong palPack = palInfo
                    | ((ulong)ReadPalHalf(palAddr) << 16)
                    | ((ulong)ReadPalHalf(palAddr + 2u) << 32)
                    | ((ulong)ReadPalHalf(palAddr + 4u) << 48);
                hash = Mix64(hash, palPack ^ ReadPalHalf(palAddr + 6u));
            }
        }
        else if (fmt != 7)
        {
            uint palBaseAddr = fmt == 2 ? (paletteBase << 3) : (paletteBase << 4);
            int palEntries = fmt switch
            {
                1 => 32,
                2 => 4,
                3 => 16,
                4 => 256,
                6 => 8,
                _ => 0,
            };
            for (int p = 0; p < palEntries; p += 2)
            {
                uint pair = ReadPalHalf(palBaseAddr + (uint)(p << 1))
                    | ((uint)ReadPalHalf(palBaseAddr + (uint)((p + 1) << 1)) << 16);
                hash = Mix64(hash, pair);
            }
        }

        return hash;
    }

    private void DecodeNdsTextureToStaging(uint texParam, uint paletteBase, int fmt, int width, int height, uint* dst)
    {
        uint address = (texParam & 0xFFFFu) << 3;
        uint alpha0 = (texParam & (1u << 29)) != 0 ? 0u : 31u;
        int texels = width * height;

        switch (fmt)
        {
            case 1: // A3I5
            {
                uint palBase = paletteBase << 4;
                for (int i = 0; i < texels; i++)
                {
                    uint v = ReadTexByte(address + (uint)i);
                    uint c = ReadPalHalf(palBase + ((v & 0x1Fu) << 1));
                    uint a = ((v >> 3) & 0x1Cu) + (v >> 6);
                    dst[i] = PackAtlasTexel(c, a);
                }
                break;
            }
            case 2: // 2bpp (4-color)
            {
                uint palBase = paletteBase << 3;
                uint* pal = stackalloc uint[4];
                pal[0] = PackAtlasTexel(ReadPalHalf(palBase), alpha0);
                for (int p = 1; p < 4; p++) pal[p] = PackAtlasTexel(ReadPalHalf(palBase + (uint)(p << 1)), 31u);
                for (int i = 0; i < texels; i += 4)
                {
                    uint b = ReadTexByte(address + (uint)(i >> 2));
                    dst[i] = pal[b & 3u];
                    dst[i + 1] = pal[(b >> 2) & 3u];
                    dst[i + 2] = pal[(b >> 4) & 3u];
                    dst[i + 3] = pal[(b >> 6) & 3u];
                }
                break;
            }
            case 3: // 4bpp (16-color)
            {
                uint palBase = paletteBase << 4;
                uint* pal = stackalloc uint[16];
                pal[0] = PackAtlasTexel(ReadPalHalf(palBase), alpha0);
                for (int p = 1; p < 16; p++) pal[p] = PackAtlasTexel(ReadPalHalf(palBase + (uint)(p << 1)), 31u);
                for (int i = 0; i < texels; i += 2)
                {
                    uint b = ReadTexByte(address + (uint)(i >> 1));
                    dst[i] = pal[b & 0xFu];
                    dst[i + 1] = pal[b >> 4];
                }
                break;
            }
            case 4: // 8bpp (256-color)
            {
                uint palBase = paletteBase << 4;
                uint* pal = stackalloc uint[256];
                pal[0] = PackAtlasTexel(ReadPalHalf(palBase), alpha0);
                for (int p = 1; p < 256; p++) pal[p] = PackAtlasTexel(ReadPalHalf(palBase + (uint)(p << 1)), 31u);
                for (int i = 0; i < texels; i++)
                {
                    dst[i] = pal[ReadTexByte(address + (uint)i)];
                }
                break;
            }
            case 5: // 4x4 compressed texel
            {
                int blocksX = width >> 2;
                int blocksY = height >> 2;
                uint* lut = stackalloc uint[4];
                for (int by = 0; by < blocksY; by++)
                {
                    for (int bx = 0; bx < blocksX; bx++)
                    {
                        uint blockAddr = (address + (uint)((by * blocksX + bx) << 2)) & 0x7FFFFu;
                        uint slot1 = 0x20000u + ((blockAddr & 0x1FFFCu) >> 1) + (blockAddr >= 0x40000u ? 0x10000u : 0u);
                        uint paletteInfo = ReadTexHalf(slot1);
                        uint palAddr = (paletteBase << 4) + ((paletteInfo & 0x3FFFu) << 2);
                        uint mode = paletteInfo >> 14;

                        uint c0 = ReadPalHalf(palAddr);
                        uint c1 = ReadPalHalf(palAddr + 2u);
                        uint c2 = mode == 1u ? MixBgr555(c0, c1, 1u, 1u, 1)
                            : mode == 3u ? MixBgr555(c0, c1, 5u, 3u, 3)
                            : ReadPalHalf(palAddr + 4u);
                        uint c3;
                        uint a3 = 31u;
                        if (mode == 2u) c3 = ReadPalHalf(palAddr + 6u);
                        else if (mode == 3u) c3 = MixBgr555(c0, c1, 3u, 5u, 3);
                        else { c3 = 0u; a3 = 0u; }

                        lut[0] = PackAtlasTexel(c0, 31u);
                        lut[1] = PackAtlasTexel(c1, 31u);
                        lut[2] = PackAtlasTexel(c2, 31u);
                        lut[3] = PackAtlasTexel(c3, a3);

                        int dstBase = (by << 2) * width + (bx << 2);
                        for (int ty = 0; ty < 4; ty++)
                        {
                            uint rowAddr = (blockAddr + (uint)ty) & 0x7FFFFu;
                            uint rowByte = (rowAddr >= 0x20000u && rowAddr < 0x40000u) ? 0u : ReadTexByte(rowAddr);
                            int rowDst = dstBase + ty * width;
                            dst[rowDst] = lut[rowByte & 3u];
                            dst[rowDst + 1] = lut[(rowByte >> 2) & 3u];
                            dst[rowDst + 2] = lut[(rowByte >> 4) & 3u];
                            dst[rowDst + 3] = lut[(rowByte >> 6) & 3u];
                        }
                    }
                }
                break;
            }
            case 6: // A5I3
            {
                uint palBase = paletteBase << 4;
                uint* palColors = stackalloc uint[8];
                for (int p = 0; p < 8; p++) palColors[p] = ReadPalHalf(palBase + (uint)(p << 1));
                for (int i = 0; i < texels; i++)
                {
                    uint v = ReadTexByte(address + (uint)i);
                    dst[i] = PackAtlasTexel(palColors[v & 7u], v >> 3);
                }
                break;
            }
            default: // Fmt 7: Direct 16-bit
            {
                for (int i = 0; i < texels; i++)
                {
                    uint c = ReadTexHalf(address + (uint)(i << 1));
                    dst[i] = PackAtlasTexel(c, (c & 0x8000u) != 0 ? 31u : 0u);
                }
                break;
            }
        }
    }

    private bool ResolveFrameTextures(uint disp3dcnt, int mainOffset, int mainCount, int marginOffset, int marginCount)
    {
        _hw3dPendingUploads.Clear();
        _hw3dAtlasStagingOffset = 0;
        _hw3dFrameIndex++;

        if ((disp3dcnt & 1u) == 0u || (mainCount <= 0 && marginCount <= 0))
        {
            return true;
        }

        PrepareHw3DVramMaps();

        for (int attempt = 0; attempt < 2; attempt++)
        {
            bool overflowed = false;
            for (int listIdx = 0; listIdx < 2 && !overflowed; listIdx++)
            {
                int listOffset = listIdx == 0 ? mainOffset : marginOffset;
                int listCount = listIdx == 0 ? mainCount : marginCount;
                for (int i = 0; i < listCount; i++)
                {
                    int polyOffset = listOffset + i * PolygonWords * sizeof(uint);
                uint header3 = ReadFrameU32(polyOffset + 3 * sizeof(uint));
                if ((header3 & ShadowMaskFlag) != 0 || (int)(header3 & 0xF) < 3) continue;

                uint texParam = ReadFrameU32(polyOffset + sizeof(uint));
                int fmt = (int)((texParam >> 26) & 7u);
                if (fmt == 0) continue;

                uint palBase = ReadFrameU32(polyOffset + 2 * sizeof(uint));
                ulong key = ((ulong)(texParam & 0x3FF0FFFFu) << 32) | palBase;

                if (_hw3dAtlasCache.TryGetValue(key, out var entry) && entry.LastSeenFrame == _hw3dFrameIndex)
                {
                    continue; // Already validated this frame.
                }

                int w = 8 << (int)((texParam >> 20) & 7u);
                int h = 8 << (int)((texParam >> 23) & 7u);
                if (w > Hw3DAtlasSize || h > Hw3DAtlasSize) return false;

                ulong contentHash = ComputeTextureContentHash(texParam, palBase, fmt, w, h);

                if (entry.Width == w && entry.Height == h && _hw3dAtlasCache.ContainsKey(key))
                {
                    if (entry.ContentHash == contentHash)
                    {
                        entry.LastSeenFrame = _hw3dFrameIndex;
                        _hw3dAtlasCache[key] = entry;
                        continue;
                    }

                    // Existing slot dirty -> re-decode and upload to same atlas rect.
                    int bytes = w * h * 4;
                    if (_hw3dAtlasStagingOffset + bytes > Hw3DAtlasStagingBytes) return false;
                    DecodeNdsTextureToStaging(texParam, palBase, fmt, w, h, (uint*)(_hw3dAtlasStagingPtr + _hw3dAtlasStagingOffset));
                    _hw3dPendingUploads.Add(new BufferImageCopy
                    {
                        BufferOffset = (ulong)_hw3dAtlasStagingOffset,
                        ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                        ImageOffset = new Offset3D(entry.X, entry.Y, 0),
                        ImageExtent = new Extent3D((uint)w, (uint)h, 1),
                    });
                    _hw3dAtlasStagingOffset += bytes;
                    entry.ContentHash = contentHash;
                    entry.LastSeenFrame = _hw3dFrameIndex;
                    _hw3dAtlasCache[key] = entry;
                    continue;
                }

                // Allocate new rect from shelf allocator.
                if (_hw3dAtlasCursorX + w > Hw3DAtlasSize)
                {
                    _hw3dAtlasCursorY += _hw3dAtlasShelfHeight;
                    _hw3dAtlasCursorX = 0;
                    _hw3dAtlasShelfHeight = 0;
                }
                if (_hw3dAtlasCursorY + h > Hw3DAtlasSize)
                {
                    // Atlas full: reset cache and retry once from scratch for this frame.
                    _hw3dAtlasCache.Clear();
                    _hw3dPendingUploads.Clear();
                    _hw3dAtlasCursorX = 0;
                    _hw3dAtlasCursorY = 0;
                    _hw3dAtlasShelfHeight = 0;
                    _hw3dAtlasStagingOffset = 0;
                    _hw3dDiagAtlasResets++;
                    overflowed = true;
                    break;
                }

                int uploadBytes = w * h * 4;
                if (_hw3dAtlasStagingOffset + uploadBytes > Hw3DAtlasStagingBytes) return false;

                ushort ax = (ushort)_hw3dAtlasCursorX;
                ushort ay = (ushort)_hw3dAtlasCursorY;
                _hw3dAtlasCursorX += w;
                if (h > _hw3dAtlasShelfHeight) _hw3dAtlasShelfHeight = h;

                DecodeNdsTextureToStaging(texParam, palBase, fmt, w, h, (uint*)(_hw3dAtlasStagingPtr + _hw3dAtlasStagingOffset));
                _hw3dPendingUploads.Add(new BufferImageCopy
                {
                    BufferOffset = (ulong)_hw3dAtlasStagingOffset,
                    ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                    ImageOffset = new Offset3D(ax, ay, 0),
                    ImageExtent = new Extent3D((uint)w, (uint)h, 1),
                });
                _hw3dAtlasStagingOffset += uploadBytes;

                    _hw3dAtlasCache[key] = new Hw3DAtlasEntry
                    {
                        X = ax,
                        Y = ay,
                        Width = (ushort)w,
                        Height = (ushort)h,
                        ContentHash = contentHash,
                        LastSeenFrame = _hw3dFrameIndex,
                    };
                }
            }

            if (!overflowed) return true;
        }

        return false;
    }

    private void WriteHw3DUniforms(uint disp3dcnt)
    {
        uint alphaTestRef = (disp3dcnt & 4u) != 0 ? (uint)(ReadFrameU8(ControlRegistersOffset + 0x10) & 0x1F) : 0u;
        uint fogColor = ReadFrameU32(ControlRegistersOffset + 0x28);
        uint fogOffset = (uint)(ReadFrameU16(ControlRegistersOffset + 0x2C) & 0x7FFF) * 0x200u;

        _hw3dUniformPtr[0] = disp3dcnt;
        _hw3dUniformPtr[1] = alphaTestRef;
        _hw3dUniformPtr[2] = fogColor;
        _hw3dUniformPtr[3] = fogOffset;

        for (int i = 0; i < 32; i++)
        {
            _hw3dUniformPtr[4 + i] = (uint)(ReadFrameU8(ControlRegistersOffset + 0x30 + i) & 0x7F);
        }

        for (int i = 0; i < 32; i++)
        {
            _hw3dUniformPtr[36 + i] = ExpandBgr555ToRgb6(ReadFrameU16(ControlRegistersOffset + 0x50 + i * 2));
        }
    }

    private bool IsEngineABg0HofsZero()
    {
        int stride = VideoFrame.WordsPerLine * sizeof(uint);
        for (int line = 0; line < Video.VisibleLines; line++)
        {
            if ((ReadFrameU16(line * stride + 0x10) & 0x1FFu) != 0u)
            {
                return false;
            }
        }
        return true;
    }

    private bool TryPackHw3DVertices(uint disp3dcnt, uint margin, bool zeroBg0Hofs)
    {
        int mainCount = _uploadedMainPolygonCount;
        int mainOffset = _uploadedPolygonsOffset;
        int marginCount = margin > 0 ? (int)ReadFrameU32(RenderingOffset + 3 * sizeof(uint)) : 0;
        int marginOffset = margin > 0 ? (int)ReadFrameU32(RenderingOffset + 4 * sizeof(uint)) * sizeof(uint) : 0;
        _hw3dOpaqueBatches.Clear();
        _hw3dTranslucentBatches.Clear();
        _hw3dWindowPassCount = 0;
        _hw3dOpaqueVertexCount = 0;
        _hw3dTranslucentVertexCount = 0;

        int screenOffset = margin > 0 ? marginOffset : mainOffset;
        int screenCount = margin > 0 ? marginCount : mainCount;
        bool screenCullX = margin > 0;
        if (!ResolveFrameTextures(disp3dcnt, margin > 0 ? 0 : mainOffset, margin > 0 ? 0 : mainCount, marginOffset, marginCount))
        {
            return false;
        }

        int writeCursor = 0;
        int w3d = (int)_hw3dTargetWidth;
        if (!PackHw3DWindow(ScreenWindow, screenOffset, screenCount, disp3dcnt, 0, ref writeCursor, cullX: screenCullX, cullMinX: 0, cullMaxX: w3d))
        {
            return false;
        }
        if (margin > 0)
        {
            int marginPx = Math.Clamp((int)margin * _hw3dScale, 0, w3d);
            int leftCullMin = -w3d;
            int leftCullMax = 0;
            int rightCullMin = w3d;
            int rightCullMax = w3d * 2;
            if (zeroBg0Hofs && marginPx > 0 && marginPx < w3d)
            {
                int leftX0 = (w3d - marginPx) & ~31;
                int rightW = Math.Min(w3d, (marginPx + 31) & ~31);
                leftCullMin = -w3d + leftX0;
                rightCullMax = w3d + rightW;
            }
            if (!PackHw3DWindow(LeftWindow, marginOffset, marginCount, disp3dcnt, -w3d, ref writeCursor, cullX: true, cullMinX: leftCullMin, cullMaxX: leftCullMax) ||
                !PackHw3DWindow(RightWindow, marginOffset, marginCount, disp3dcnt, w3d, ref writeCursor, cullX: true, cullMinX: rightCullMin, cullMaxX: rightCullMax))
            {
                return false;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool PolygonIntersectsWindowX(int vertexBase, int vertexCount, int minX, int maxX)
    {
        int lo = int.MaxValue;
        int hi = int.MinValue;
        for (int v = 0; v < vertexCount; v++)
        {
            int x = (short)(ReadFrameU32(vertexBase + v * VertexWords * sizeof(uint)) & 0xFFFF);
            if (x < lo) lo = x;
            if (x > hi) hi = x;
        }
        return hi >= minX && lo < maxX;
    }

    private bool PackHw3DWindow(uint windowIndex, int listOffset, int polygonCount, uint disp3dcnt, int originPx, ref int writeCursor, bool cullX, int cullMinX, int cullMaxX)
    {
        int opaqueVertices = 0;
        int translucentVertices = 0;
        for (int i = 0; i < polygonCount; i++)
        {
            int polyOffset = listOffset + i * PolygonWords * sizeof(uint);
            uint header3 = ReadFrameU32(polyOffset + 3 * sizeof(uint));
            int vertexCount = (int)(header3 & 0xF);
            if (vertexCount < 3 || (header3 & ShadowMaskFlag) != 0)
            {
                continue;
            }
            if (cullX && !PolygonIntersectsWindowX(polyOffset + PolygonHeaderWords * sizeof(uint), vertexCount, cullMinX, cullMaxX))
            {
                continue;
            }

            uint attributes = ReadFrameU32(polyOffset);
            uint texParam = ReadFrameU32(polyOffset + sizeof(uint));
            int fmt = (int)((texParam >> 26) & 7u);
            uint rawAlpha = (attributes >> 16) & 0x1Fu;
            bool isTranslucent = fmt is 1 or 6 || (rawAlpha > 0u && rawAlpha < 31u);

            int count = (vertexCount - 2) * 3;
            if (isTranslucent) translucentVertices += count;
            else opaqueVertices += count;
        }

        if (writeCursor + opaqueVertices + translucentVertices > Hw3DVertexCapacity)
        {
            return false;
        }

        bool texMappingEnabled = (disp3dcnt & 1u) != 0u;
        int opaqueStart = writeCursor;
        int opaqueWrite = opaqueStart;
        int translucentWrite = opaqueStart + opaqueVertices;
        int opaqueBatchStart = _hw3dOpaqueBatches.Count;
        int batchStart = _hw3dTranslucentBatches.Count;

        for (int i = 0; i < polygonCount; i++)
        {
            int polyOffset = listOffset + i * PolygonWords * sizeof(uint);
            uint header3 = ReadFrameU32(polyOffset + 3 * sizeof(uint));
            int vertexCount = (int)(header3 & 0xF);
            if (vertexCount < 3 || (header3 & ShadowMaskFlag) != 0)
            {
                continue;
            }
            if (cullX && !PolygonIntersectsWindowX(polyOffset + PolygonHeaderWords * sizeof(uint), vertexCount, cullMinX, cullMaxX))
            {
                continue;
            }

            uint attributes = ReadFrameU32(polyOffset);
            uint texParam = ReadFrameU32(polyOffset + sizeof(uint));
            uint palBase = ReadFrameU32(polyOffset + 2 * sizeof(uint));
            int fmt = (int)((texParam >> 26) & 7u);
            uint rawAlpha = (attributes >> 16) & 0x1Fu;
            bool isTranslucent = fmt is 1 or 6 || (rawAlpha > 0u && rawAlpha < 31u);
            bool depthEqual = (attributes & (1u << 14)) != 0;
            uint polyAlpha = rawAlpha == 0u ? 31u : rawAlpha;

            uint texXY = 0u;
            uint texWH = 0u;
            uint flags = (((attributes >> 4) & 3u) << 5) | ((attributes & (1u << 15)) != 0 ? 0x80u : 0u);
            if (texMappingEnabled && fmt != 0)
            {
                ulong key = ((ulong)(texParam & 0x3FF0FFFFu) << 32) | palBase;
                if (_hw3dAtlasCache.TryGetValue(key, out var entry))
                {
                    texXY = entry.X | ((uint)entry.Y << 16);
                    texWH = entry.Width | ((uint)entry.Height << 16);
                    flags |= 1u;
                    if ((texParam & (1u << 16)) != 0) flags |= 2u;  // repeatS
                    if ((texParam & (1u << 17)) != 0) flags |= 4u;  // repeatT
                    if ((texParam & (1u << 18)) != 0) flags |= 8u;  // flipS
                    if ((texParam & (1u << 19)) != 0) flags |= 16u; // flipT
                }
                else
                {
                    _hw3dDiagAtlasMisses++;
                }
            }

            int vertexBase = polyOffset + PolygonHeaderWords * sizeof(uint);
            int triVertCount = (vertexCount - 2) * 3;
            int write = isTranslucent ? translucentWrite : opaqueWrite;

            if (isTranslucent)
            {
                bool updatesDepth = (attributes & (1u << 11)) != 0;
                int batchCount = _hw3dTranslucentBatches.Count;
                if (batchCount > batchStart &&
                    _hw3dTranslucentBatches[batchCount - 1].UpdatesDepth == updatesDepth &&
                    _hw3dTranslucentBatches[batchCount - 1].DepthEqual == depthEqual)
                {
                    var prev = _hw3dTranslucentBatches[batchCount - 1];
                    _hw3dTranslucentBatches[batchCount - 1] = new Hw3DTranslucentBatch(prev.StartVertex, prev.VertexCount + triVertCount, updatesDepth, depthEqual);
                }
                else
                {
                    _hw3dTranslucentBatches.Add(new Hw3DTranslucentBatch(write, triVertCount, updatesDepth, depthEqual));
                }
            }
            else
            {
                int opaqueBatchCount = _hw3dOpaqueBatches.Count;
                if (opaqueBatchCount > opaqueBatchStart &&
                    _hw3dOpaqueBatches[opaqueBatchCount - 1].DepthEqual == depthEqual)
                {
                    var prev = _hw3dOpaqueBatches[opaqueBatchCount - 1];
                    _hw3dOpaqueBatches[opaqueBatchCount - 1] = new Hw3DOpaqueBatch(prev.StartVertex, prev.VertexCount + triVertCount, depthEqual);
                }
                else
                {
                    _hw3dOpaqueBatches.Add(new Hw3DOpaqueBatch(write, triVertCount, depthEqual));
                }
            }

            for (int v = 1; v + 1 < vertexCount; v++)
            {
                WriteHw3DVertex(ref write, vertexBase, 0, polyAlpha, texXY, texWH, flags, originPx);
                WriteHw3DVertex(ref write, vertexBase, v, polyAlpha, texXY, texWH, flags, originPx);
                WriteHw3DVertex(ref write, vertexBase, v + 1, polyAlpha, texXY, texWH, flags, originPx);
            }

            if (isTranslucent) translucentWrite = write;
            else opaqueWrite = write;
        }

        _hw3dWindowPasses[_hw3dWindowPassCount++] = new Hw3DWindowPass
        {
            WindowIndex = windowIndex,
            OpaqueStart = opaqueStart,
            OpaqueCount = opaqueVertices,
            OpaqueBatchStart = opaqueBatchStart,
            OpaqueBatchCount = _hw3dOpaqueBatches.Count - opaqueBatchStart,
            TranslucentBatchStart = batchStart,
            TranslucentBatchCount = _hw3dTranslucentBatches.Count - batchStart,
        };
        if (windowIndex == 0) _hw3dDiagLastMainPolys = polygonCount;
        else _hw3dDiagLastMarginPolys = polygonCount;
        _hw3dDiagLastWindowPasses = _hw3dWindowPassCount;
        _hw3dOpaqueVertexCount += opaqueVertices;
        _hw3dTranslucentVertexCount += translucentVertices;
        writeCursor += opaqueVertices + translucentVertices;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteHw3DVertex(ref int write, int vertexBase, int vertex, uint alpha, uint texXY, uint texWH, uint flags, int originPx)
    {
        int offset = vertexBase + vertex * VertexWords * sizeof(uint);
        uint pos = ReadFrameU32(offset);
        int x = (short)(pos & 0xFFFF);
        int y = (short)(pos >> 16);
        int depth = (int)ReadFrameU32(offset + 4);
        int wValue = (int)ReadFrameU32(offset + 8);
        if (y < 0) _hw3dDiagYNegVerts++;
        else if (y >= _hw3dTargetHeight) _hw3dDiagYOverVerts++;
        if (wValue <= 0) _hw3dDiagWNonPosVerts++;
        uint color = ReadFrameU32(offset + 12);
        uint uv = ReadFrameU32(offset + 16);

        Hw3DVertex* v = _hw3dVertices + write++;
        // NDS 在整数像素坐标 (px, py) 处采样，而 Vulkan 在像素中心 (px+0.5, py+0.5) 采样；
        // 统一平移 +0.49px 可保持全部共享边 100% 严密无缝、避免整数左/上边浮点丢像素，同时把 UV/深度相位误差从 0.50px 降至 0.01px。
        v->NdcX = (x - originPx + 0.49f) * (2.0f / _hw3dTargetWidth) - 1.0f;
        v->NdcY = (y + 0.49f) * (2.0f / _hw3dTargetHeight) - 1.0f;
        v->Depth = Math.Clamp(depth / 16777215.0f, 0.0f, 0.999999f);
        v->W = wValue > 0 ? wValue : 1.0f;
        v->R = (int)((color & 0x3FF) >> 3);
        v->G = (int)(((color >> 10) & 0x3FF) >> 3);
        v->B = (int)(((color >> 20) & 0x3FF) >> 3);
        v->A = alpha;
        v->U = (short)(uv & 0xFFFF) / 16.0f;
        v->V = (short)(uv >> 16) / 16.0f;
        v->TexXY = texXY;
        v->TexWH = texWH;
        v->Flags = flags;
        v->Reserved = 0u;
    }

    private void EmitHw3DStats(int polygonCount)
    {
        long now = Stopwatch.GetTimestamp();
        if (now - _hw3dLastStatsTicks < Stopwatch.Frequency)
        {
            return;
        }
        _hw3dLastStatsTicks = now;

        int opaque = 0, translucent = 0, tri = 0, quad = 0, more = 0, wire = 0, dot = 0, shadowMask = 0, shadow = 0;
        int[] formats = new int[8];
        uint[] uniqueTex = new uint[256];
        uint[] uniquePal = new uint[256];
        long textureBytes = 0;
        int unique = 0;
        for (int i = 0; i < polygonCount; i++)
        {
            int polyOffset = _uploadedPolygonsOffset + i * PolygonWords * sizeof(uint);
            uint attributes = ReadFrameU32(polyOffset);
            uint texture = ReadFrameU32(polyOffset + 4);
            uint palette = ReadFrameU32(polyOffset + 8);
            uint header3 = ReadFrameU32(polyOffset + 12);
            int fmt = (int)((texture >> 26) & 7);
            uint alpha = (attributes >> 16) & 0x1F;
            bool isWireframe = alpha == 0;
            bool isTrans = fmt is 1 or 6 || (alpha > 0 && alpha < 31);
            if (isTrans) translucent++; else opaque++;
            int vc = (int)(header3 & 0xF);
            if (vc == 3) tri++; else if (vc == 4) quad++; else if (vc > 4) more++;
            if (isWireframe) wire++;
            if ((header3 & DotFlag) != 0) dot++;
            if ((header3 & ShadowMaskFlag) != 0) shadowMask++;
            if ((header3 & ShadowFlag) != 0) shadow++;
            formats[fmt]++;
            bool seen = false;
            for (int k = 0; k < unique; k++)
            {
                if (uniqueTex[k] == texture && uniquePal[k] == palette) { seen = true; break; }
            }
            if (!seen && unique < uniqueTex.Length)
            {
                uniqueTex[unique] = texture;
                uniquePal[unique] = palette;
                int texWidth = 8 << (int)((texture >> 20) & 7);
                int texHeight = 8 << (int)((texture >> 23) & 7);
                textureBytes += (long)texWidth * texHeight * 4;
                unique++;
            }
        }
        uint disp3d = ReadFrameU32(RenderingOffset) & 0xFFFF;
        int mappedTexKb = 0, mappedPalKb = 0;
        for (int k = 0; k < 512; k++) if (_hw3dTexKbOffsets[k] != -1) mappedTexKb++;
        for (int k = 0; k < 128; k++) if (_hw3dPalKbOffsets[k] != -1) mappedPalKb++;
        string vramHex = $"{_hw3dLine0VramCnt[0]:X2}/{_hw3dLine0VramCnt[1]:X2}/{_hw3dLine0VramCnt[2]:X2}/{_hw3dLine0VramCnt[3]:X2}/{_hw3dLine0VramCnt[4]:X2}/{_hw3dLine0VramCnt[5]:X2}/{_hw3dLine0VramCnt[6]:X2}";
        Log($"hw3d-stats: polys={polygonCount} opaque={opaque} translucent={translucent} tri={tri} quad={quad} >4={more} wire={wire} dot={dot} shadowMask={shadowMask} shadow={shadow} fmt={string.Join('/', formats)} uniqueTex={unique} atlasCached={_hw3dAtlasCache.Count} uploads={_hw3dPendingUploads.Count} estRgbaKB={textureBytes / 1024} disp3dcnt=0x{disp3d:X4} texKb={mappedTexKb} palKb={mappedPalKb} vram={vramHex}");
    }

    private bool TryRunHw3D(DrawParameters parameters, bool force = false, bool directComposite = false)
    {
        if (!CanUseHw3D(parameters, force))
        {
            return false;
        }

        uint disp3dcnt = ReadFrameU32(RenderingOffset) & 0xFFFFu;
        bool zeroBg0Hofs = IsEngineABg0HofsZero();

        long packStart = Stopwatch.GetTimestamp();
        if (!TryPackHw3DVertices(disp3dcnt, parameters.Margin, zeroBg0Hofs))
        {
            return false;
        }
        WriteHw3DUniforms(disp3dcnt);
        long packEnd = Stopwatch.GetTimestamp();
        _hw3dPackTicks = packEnd - packStart;
        Interlocked.Add(ref s_hw3dPackTicks, _hw3dPackTicks);
        Interlocked.Increment(ref s_hw3dFrames);
        EmitHw3DStats(_uploadedMainPolygonCount);

        // Upload dirty texture atlas rects (or initialize layout once on first frame).
        if (!_hw3dAtlasInitialized || _hw3dPendingUploads.Count > 0)
        {
            var toDst = new ImageMemoryBarrier
            {
                SType = StructureType.ImageMemoryBarrier,
                SrcAccessMask = _hw3dAtlasInitialized ? AccessFlags.ShaderReadBit : 0,
                DstAccessMask = AccessFlags.TransferWriteBit,
                OldLayout = _hw3dAtlasInitialized ? ImageLayout.ShaderReadOnlyOptimal : ImageLayout.Undefined,
                NewLayout = ImageLayout.TransferDstOptimal,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Image = _hw3dAtlas,
                SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
            };
            _vulkan.Api.CmdPipelineBarrier(_commandBuffer,
                _hw3dAtlasInitialized ? PipelineStageFlags.FragmentShaderBit : PipelineStageFlags.TopOfPipeBit,
                PipelineStageFlags.TransferBit, 0, 0, null, 0, null, 1, &toDst);

            if (_hw3dPendingUploads.Count > 0)
            {
                var span = CollectionsMarshal.AsSpan(_hw3dPendingUploads);
                fixed (BufferImageCopy* pCopies = span)
                {
                    _vulkan.Api.CmdCopyBufferToImage(_commandBuffer, _hw3dAtlasStagingBuffer, _hw3dAtlas,
                        ImageLayout.TransferDstOptimal, (uint)span.Length, pCopies);
                }
            }

            var toShader = new ImageMemoryBarrier
            {
                SType = StructureType.ImageMemoryBarrier,
                SrcAccessMask = AccessFlags.TransferWriteBit,
                DstAccessMask = AccessFlags.ShaderReadBit,
                OldLayout = ImageLayout.TransferDstOptimal,
                NewLayout = ImageLayout.ShaderReadOnlyOptimal,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Image = _hw3dAtlas,
                SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
            };
            _vulkan.Api.CmdPipelineBarrier(_commandBuffer, PipelineStageFlags.TransferBit,
                PipelineStageFlags.FragmentShaderBit, 0, 0, null, 0, null, 1, &toShader);
            _hw3dAtlasInitialized = true;
        }

        uint clearColorWord = ReadFrameU32(ControlRegistersOffset + 0x20);
        uint clearDepthHalf = ReadFrameU16(ControlRegistersOffset + 0x24);
        uint expandR = Expand5To6(clearColorWord & 0x1Fu);
        uint expandG = Expand5To6((clearColorWord >> 5) & 0x1Fu);
        uint expandB = Expand5To6((clearColorWord >> 10) & 0x1Fu);
        uint clearAlpha = (clearColorWord >> 16) & 0x1Fu;
        uint clearDepth = (clearDepthHalf & 0x7FFFu) * 0x200u + (((clearDepthHalf & 0x7FFFu) + 1) / 0x8000u) * 0x1FFu;
        _hw3dCheckClearPixel = expandR | (expandG << 8) | (expandB << 16) | (clearAlpha << 24);
        _hw3dCheckMargin = parameters.Margin;

        // 当 DISP3DCNT 开启 FogEnable(bit7) 且 CLEAR_COLOR 置 FogFlag(bit15) 时，
        // Compute 的 FinishRendering 会对未覆盖的清屏像素按 ClearDepth 施加雾化；
        // Hw3D 片元着色器只覆盖三角形内部，因此需在 CPU 端预算出雾化后的 ClearColor 以对齐背景像素。
        uint clearR = expandR;
        uint clearG = expandG;
        uint clearB = expandB;
        uint clearA = clearAlpha;
        if ((disp3dcnt & 0x80u) != 0u && (clearColorWord & 0x8000u) != 0u)
        {
            uint fogColor = ReadFrameU32(ControlRegistersOffset + 0x28);
            uint fogOffset = (uint)(ReadFrameU16(ControlRegistersOffset + 0x2C) & 0x7FFFu) * 0x200u;
            uint shift = (disp3dcnt >> 8) & 0xFu;
            uint index = 0u;
            uint fraction = 0u;
            if (clearDepth >= fogOffset)
            {
                uint diff = (clearDepth - fogOffset) >> 2;
                if (shift >= 17u || (diff >> (int)(17u - shift)) >= 32u)
                {
                    index = 32u;
                }
                else
                {
                    uint scaled = diff << (int)shift;
                    index = scaled >> 17;
                    fraction = scaled & 0x1FFFFu;
                }
            }

            uint lowerIdx = index == 0u ? 0u : index - 1u;
            uint upperIdx = Math.Min(index, 31u);
            uint lower = (uint)(ReadFrameU8(ControlRegistersOffset + 0x30 + (int)lowerIdx) & 0x7F);
            uint upper = (uint)(ReadFrameU8(ControlRegistersOffset + 0x30 + (int)upperIdx) & 0x7F);
            uint density = (lower * (0x20000u - fraction) + upper * fraction) >> 17;
            if (density >= 127u) density = 128u;

            if ((disp3dcnt & 0x40u) == 0u)
            {
                uint fogR = Expand5To6(fogColor & 0x1Fu);
                uint fogG = Expand5To6((fogColor >> 5) & 0x1Fu);
                uint fogB = Expand5To6((fogColor >> 10) & 0x1Fu);
                clearR = (fogR * density + clearR * (128u - density)) >> 7;
                clearG = (fogG * density + clearG * (128u - density)) >> 7;
                clearB = (fogB * density + clearB * (128u - density)) >> 7;
            }

            uint firstBoundary = fogOffset + (0x80000u >> (int)shift);
            uint fogAlpha = clearDepth < firstBoundary ? 31u : ((fogColor >> 16) & 0x1Fu);
            clearA = (fogAlpha * density + clearA * (128u - density)) >> 7;
        }

        // Pass 1: Render 3D scene in full [0, 1] dynamic range for accurate blending.
        var clearValues = stackalloc ClearValue[2];
        clearValues[0].Color = new ClearColorValue
        {
            Float32_0 = clearR / 63.0f,
            Float32_1 = clearG / 63.0f,
            Float32_2 = clearB / 63.0f,
            Float32_3 = clearA / 31.0f,
        };
        clearValues[1].DepthStencil = new ClearDepthStencilValue { Depth = clearDepth / 16777215.0f, Stencil = 0 };
        var renderArea = new Rect2D { Offset = new Offset2D(0, 0), Extent = new Extent2D(_hw3dTargetWidth, _hw3dTargetHeight) };
        var viewport = new Viewport
        {
            X = 0, Y = 0, Width = _hw3dTargetWidth, Height = _hw3dTargetHeight,
            MinDepth = 0, MaxDepth = 1,
        };
        var begin = new RenderPassBeginInfo
        {
            SType = StructureType.RenderPassBeginInfo,
            RenderPass = _hw3dRenderPass,
            RenderArea = renderArea,
            ClearValueCount = 2,
            PClearValues = clearValues,
        };
        var packBegin = new RenderPassBeginInfo
        {
            SType = StructureType.RenderPassBeginInfo,
            RenderPass = _hw3dPackRenderPass,
            RenderArea = renderArea,
        };
        ulong windowSizeBytes = 7UL * _hw3dTargetWidth * _hw3dTargetHeight * sizeof(uint);
        bool alphaBlendingEnabled = (disp3dcnt & 8u) != 0u;
        DescriptorSet sceneSet = _hw3dSet;
        Buffer vb = _hw3dVertexBuffer;
        ulong vbOffset = 0;
        uint mode = (uint)Hw3DDebugMode;

        int marginPx = Math.Clamp((int)parameters.Margin * _hw3dScale, 0, (int)_hw3dTargetWidth);
        int leftX0 = ((int)_hw3dTargetWidth - marginPx) & ~31;
        int rightW = Math.Min((int)_hw3dTargetWidth, (marginPx + 31) & ~31);
        bool skipPackCopy = directComposite && !force;
        for (int p = 0; p < _hw3dWindowPassCount; p++)
        {
            var pass = _hw3dWindowPasses[p];
            int wi = (int)pass.WindowIndex;
            if ((uint)wi >= Hw3DWindowCount) continue;
            begin.Framebuffer = _hw3dFramebuffer[wi];
            packBegin.Framebuffer = _hw3dPackFramebuffer[wi];
            DescriptorSet packSet = _hw3dPackSets[wi];

            Rect2D passArea = renderArea;
            Rect2D passScissor = renderArea;
            if (marginPx > 0 && marginPx < (int)_hw3dTargetWidth)
            {
                if (wi == 1)
                {
                    if (zeroBg0Hofs)
                    {
                        passArea = new Rect2D(new Offset2D(leftX0, 0), new Extent2D((uint)((int)_hw3dTargetWidth - leftX0), _hw3dTargetHeight));
                        passScissor = passArea;
                    }
                    else
                    {
                        passScissor = new Rect2D(new Offset2D((int)_hw3dTargetWidth - marginPx, 0), new Extent2D((uint)marginPx, _hw3dTargetHeight));
                    }
                }
                else if (wi == 2)
                {
                    if (zeroBg0Hofs)
                    {
                        passArea = new Rect2D(new Offset2D(0, 0), new Extent2D((uint)rightW, _hw3dTargetHeight));
                        passScissor = passArea;
                    }
                    else
                    {
                        passScissor = new Rect2D(new Offset2D(0, 0), new Extent2D((uint)marginPx, _hw3dTargetHeight));
                    }
                }
            }
            begin.RenderArea = passArea;
            packBegin.RenderArea = passArea;

            _vulkan.Api.CmdBeginRenderPass(_commandBuffer, &begin, SubpassContents.Inline);
            _vulkan.Api.CmdSetViewport(_commandBuffer, 0, 1, &viewport);
            _vulkan.Api.CmdSetScissor(_commandBuffer, 0, 1, &passScissor);
            _vulkan.Api.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _hw3dLayout, 0, 1, &sceneSet, 0, null);
            _vulkan.Api.CmdBindVertexBuffers(_commandBuffer, 0, 1, &vb, &vbOffset);
            _vulkan.Api.CmdPushConstants(_commandBuffer, _hw3dLayout, ShaderStageFlags.FragmentBit, 0, sizeof(uint), &mode);

            Pipeline lastPipeline = default;
            if (pass.OpaqueBatchCount > 0)
            {
                int opaqueBatchEnd = pass.OpaqueBatchStart + pass.OpaqueBatchCount;
                for (int b = pass.OpaqueBatchStart; b < opaqueBatchEnd; b++)
                {
                    var batch = _hw3dOpaqueBatches[b];
                    Pipeline pipe = batch.DepthEqual ? _hw3dOpaqueEqual : _hw3dOpaque;
                    if (pipe.Handle != lastPipeline.Handle)
                    {
                        _vulkan.Api.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Graphics, pipe);
                        lastPipeline = pipe;
                    }
                    _vulkan.Api.CmdDraw(_commandBuffer, (uint)batch.VertexCount, 1, (uint)batch.StartVertex, 0);
                }
            }

            if (pass.TranslucentBatchCount > 0)
            {
                int batchEnd = pass.TranslucentBatchStart + pass.TranslucentBatchCount;
                for (int b = pass.TranslucentBatchStart; b < batchEnd; b++)
                {
                    var batch = _hw3dTranslucentBatches[b];
                    Pipeline pipe = alphaBlendingEnabled
                        ? (batch.DepthEqual
                            ? (batch.UpdatesDepth ? _hw3dTranslucentWriteEqual : _hw3dTranslucentNoWriteEqual)
                            : (batch.UpdatesDepth ? _hw3dTranslucentWrite : _hw3dTranslucentNoWrite))
                        : (batch.DepthEqual
                            ? (batch.UpdatesDepth ? _hw3dOpaqueEqual : _hw3dOpaqueNoWriteEqual)
                            : (batch.UpdatesDepth ? _hw3dOpaque : _hw3dOpaqueNoWrite));
                    if (pipe.Handle != lastPipeline.Handle)
                    {
                        _vulkan.Api.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Graphics, pipe);
                        lastPipeline = pipe;
                    }
                    _vulkan.Api.CmdDraw(_commandBuffer, (uint)batch.VertexCount, 1, (uint)batch.StartVertex, 0);
                }
            }
            _vulkan.Api.CmdEndRenderPass(_commandBuffer);

            if (!skipPackCopy)
            {
                // Pass 2: Fullscreen-triangle pack pass ([0,1] -> exact NDS 6-bit RGB / 5-bit Alpha bytes).
                _vulkan.Api.CmdBeginRenderPass(_commandBuffer, &packBegin, SubpassContents.Inline);
                _vulkan.Api.CmdSetViewport(_commandBuffer, 0, 1, &viewport);
                _vulkan.Api.CmdSetScissor(_commandBuffer, 0, 1, &passScissor);
                _vulkan.Api.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Graphics, _hw3dPackPipeline);
                _vulkan.Api.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _hw3dPackLayout, 0, 1, &packSet, 0, null);
                _vulkan.Api.CmdDraw(_commandBuffer, 3, 1, 0, 0);
                _vulkan.Api.CmdEndRenderPass(_commandBuffer);

                // Copy packed target image into Output3D section of _renderingBuffer for this window.
                var region = new BufferImageCopy
                {
                    BufferOffset = pass.WindowIndex * windowSizeBytes + Hw3DOutputOffsetBytesDynamic,
                    BufferRowLength = 0,
                    BufferImageHeight = 0,
                    ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                    ImageOffset = new Offset3D(0, 0, 0),
                    ImageExtent = new Extent3D(_hw3dTargetWidth, _hw3dTargetHeight, 1),
                };
                _vulkan.Api.CmdCopyImageToBuffer(_commandBuffer, _hw3dPacked[wi], ImageLayout.TransferSrcOptimal, _renderingBuffer, 1, &region);
            }
        }

        if (!skipPackCopy)
        {
            var outputBarrier = new BufferMemoryBarrier
            {
                SType = StructureType.BufferMemoryBarrier,
                SrcAccessMask = AccessFlags.TransferWriteBit,
                DstAccessMask = AccessFlags.ShaderReadBit,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Buffer = _renderingBuffer,
                Size = Vk.WholeSize,
            };
            _vulkan.Api.CmdPipelineBarrier(_commandBuffer, PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit, 0, 0, null, 1, &outputBarrier, 0, null);
        }
        _hw3dDirectColorValid = !force;
        _hw3dDirectMargin = parameters.Margin;
        Interlocked.Increment(ref s_hw3dDrawFrames);
        return true;
    }

    private void CopyOutput3DToStaging(Buffer destination)
    {
        ulong pixelCount = Math.Min((ulong)_hw3dTargetWidth * _hw3dTargetHeight, (ulong)(4 * Hw3DWidth * Hw3DHeight));
        ulong size = pixelCount * sizeof(uint);
        var copy = new BufferCopy(Hw3DOutputOffsetBytesDynamic, 0, size);
        _vulkan.Api.CmdCopyBuffer(_commandBuffer, _renderingBuffer, destination, 1, &copy);
    }

    private void CompleteHw3DCheck()
    {
        if (!_hw3dCheckAwaitingReadback)
        {
            return;
        }
        _hw3dCheckAwaitingReadback = false;
        WaitForGPU();
        if (_hw3dCheckComputePtr == 0 || _hw3dCheckHwPtr == 0)
        {
            return;
        }

        int w = (int)_hw3dTargetWidth;
        int hRes = (int)_hw3dTargetHeight;
        int pixelCount = Math.Min(w * hRes, 4 * Hw3DWidth * Hw3DHeight);
        ReadOnlySpan<uint> compute = new ReadOnlySpan<uint>((void*)_hw3dCheckComputePtr, pixelCount);
        ReadOnlySpan<uint> hw = new ReadOnlySpan<uint>((void*)_hw3dCheckHwPtr, pixelCount);
        uint clear = _hw3dCheckClearPixel;
        int computePixels = 0, hwPixels = 0, intersection = 0, union = 0, nonClearUnion = 0;
        int cMinX = int.MaxValue, cMaxX = -1, cMinY = int.MaxValue, cMaxY = -1;
        int hMinX = int.MaxValue, hMaxX = -1, hMinY = int.MaxValue, hMaxY = -1;
        long rgbErrorSum = 0, nonClearRgbErrorSum = 0;
        int matchCount = 0;
        int hwBlackOnly = 0, hwBlackMinX = int.MaxValue, hwBlackMaxX = -1, hwBlackMinY = int.MaxValue, hwBlackMaxY = -1;
        int sampleHbX = -1, sampleHbY = -1, sampleCR = 0, sampleCG = 0, sampleCB = 0, sampleCA = 0;
        int diffMinY = int.MaxValue, diffMaxY = -1;
        Span<int> worstScore = stackalloc int[5];
        Span<int> worstIndex = stackalloc int[5];
        for (int k = 0; k < 5; k++) { worstScore[k] = -1; worstIndex[k] = -1; }
        for (int y = 0; y < hRes; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int index = (y * w) + x;
                if (index >= pixelCount) break;
                uint c = compute[index];
                uint h = hw[index];
                int cr = (int)(c & 0x3F), cg = (int)((c >> 8) & 0x3F), cb = (int)((c >> 16) & 0x3F), ca = (int)((c >> 24) & 0xFF);
                int hr = (int)(h & 0x3F), hg = (int)((h >> 8) & 0x3F), hb = (int)((h >> 16) & 0x3F), ha = (int)((h >> 24) & 0xFF);
                int dRgb = Math.Abs(cr - hr) + Math.Abs(cg - hg) + Math.Abs(cb - hb);
                rgbErrorSum += dRgb;
                bool cNonClear = c != clear;
                bool hNonClear = h != clear;
                if (cNonClear)
                {
                    computePixels++;
                    cMinX = Math.Min(cMinX, x); cMaxX = Math.Max(cMaxX, x);
                    cMinY = Math.Min(cMinY, y); cMaxY = Math.Max(cMaxY, y);
                }
                if (hNonClear)
                {
                    hwPixels++;
                    hMinX = Math.Min(hMinX, x); hMaxX = Math.Max(hMaxX, x);
                    hMinY = Math.Min(hMinY, y); hMaxY = Math.Max(hMaxY, y);
                }
                if (cNonClear && hNonClear) intersection++;
                if (cNonClear || hNonClear)
                {
                    union++;
                    nonClearUnion++;
                    nonClearRgbErrorSum += dRgb;
                }
                if (Math.Abs(cr - hr) <= 2 && Math.Abs(cg - hg) <= 2 && Math.Abs(cb - hb) <= 2 && Math.Abs(ca - ha) <= 1)
                {
                    matchCount++;
                }
                else
                {
                    if (y < diffMinY) diffMinY = y;
                    if (y > diffMaxY) diffMaxY = y;
                    if (hr <= 1 && hg <= 1 && hb <= 1 && (cr + cg + cb) > 12)
                    {
                        hwBlackOnly++;
                        if (x < hwBlackMinX) hwBlackMinX = x;
                        if (x > hwBlackMaxX) hwBlackMaxX = x;
                        if (y < hwBlackMinY) hwBlackMinY = y;
                        if (y > hwBlackMaxY) hwBlackMaxY = y;
                        if (hwBlackOnly == 1)
                        {
                            sampleHbX = x;
                            sampleHbY = y;
                            sampleCR = cr;
                            sampleCG = cg;
                            sampleCB = cb;
                            sampleCA = ca;
                        }
                        else if (hwBlackOnly == 100)
                        {
                            sampleHbX = x;
                            sampleHbY = y;
                            sampleCR = cr;
                            sampleCG = cg;
                            sampleCB = cb;
                            sampleCA = ca;
                        }
                    }
                }
                for (int k = 0; k < 5; k++)
                {
                    if (dRgb > worstScore[k])
                    {
                        for (int j = 4; j > k; j--) { worstScore[j] = worstScore[j - 1]; worstIndex[j] = worstIndex[j - 1]; }
                        worstScore[k] = dRgb;
                        worstIndex[k] = index;
                        break;
                    }
                }
            }
        }
        double iou = union > 0 ? intersection * 100.0 / union : 100.0;
        double rgbMAE = rgbErrorSum / (pixelCount * 3.0);
        double nonClearRgbMAE = nonClearUnion > 0 ? nonClearRgbErrorSum / (nonClearUnion * 3.0) : 0;
        double matchRate = matchCount * 100.0 / pixelCount;
        Log($"hw3dcheck: computePixels={computePixels} hw3dPixels={hwPixels} inter={intersection} union={union} nonClearIoU={iou:F2}% " +
            $"computeBBox=({cMinX},{cMaxX},{cMinY},{cMaxY}) hw3dBBox=({hMinX},{hMaxX},{hMinY},{hMaxY}) " +
            $"rgbMAE={rgbMAE:F2} nonClearRgbMAE={nonClearRgbMAE:F2} matchRate={matchRate:F2}% diffY=({diffMinY},{diffMaxY}) hwBlack={hwBlackOnly}({hwBlackMinY},{hwBlackMaxY}) clear=0x{clear:X8}");
        if (matchRate < 99.0 || iou < 99.9 || hwBlackOnly > 0)
        {
            for (int k = 0; k < 5; k++)
            {
                int index = worstIndex[k];
                if (index < 0) break;
                uint c = compute[index];
                uint h = hw[index];
                Log($"hw3dcheck-diff#{k + 1}: x={index % w} y={index / w} " +
                    $"compute=({c & 0x3F},{(c >> 8) & 0x3F},{(c >> 16) & 0x3F},{(c >> 24) & 0xFF}) " +
                    $"hw=({h & 0x3F},{(h >> 8) & 0x3F},{(h >> 16) & 0x3F},{(h >> 24) & 0xFF})");
            }
        }

        if (hwBlackOnly > 20)
        {
            uint disp3dcntDiag = ReadFrameU32(RenderingOffset) & 0xFFFFu;
            uint clearWordDiag = ReadFrameU32(ControlRegistersOffset + 0x20);
            Log($"hw3dcheck-black: count={hwBlackOnly} bbox=({hwBlackMinX},{hwBlackMaxX},{hwBlackMinY},{hwBlackMaxY}) sample=({sampleHbX},{sampleHbY}) compute=({sampleCR},{sampleCG},{sampleCB},{sampleCA}) mainPolys={_uploadedMainPolygonCount} scale={_hw3dTargetWidth}x{_hw3dTargetHeight} margin={_hw3dCheckMargin} disp3dcnt=0x{disp3dcntDiag:X4} clearWord=0x{clearWordDiag:X8} rearBmp={(disp3dcntDiag >> 14) & 1} fogEn={(disp3dcntDiag >> 7) & 1} clearFog={(clearWordDiag >> 15) & 1}");
        }
    }
}

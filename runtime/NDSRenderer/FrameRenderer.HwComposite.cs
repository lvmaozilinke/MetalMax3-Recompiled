using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NTRModern;
using Silk.NET.Vulkan;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace NDSRenderer;

public sealed unsafe partial class FrameRenderer
{
    /// <summary>
    /// Enables the pure-graphics Direct Hw3D + two-stage composite path (HwResolve2D 1x + HwComposite Nx).
    /// Eliminates Hw3DPack, CmdCopyImageToBuffer, and Compute RWTexture2D scatter writes on tiled GPUs (Adreno).
    /// Disabled by default so PC remains unchanged; Android enables it alongside Hw3D.
    /// </summary>
    public static bool HwCompositeEnabled = false;

    private static long s_hwCompFrames;

    public void TakeHwCompStats(out long hwCompFrames)
    {
        hwCompFrames = Interlocked.Exchange(ref s_hwCompFrames, 0);
    }

    private const int HwCompMaxMargin = 96;
    private const int HwCompMarginColsTotal = HwCompMaxMargin * 2;
    private const int HwCompLineCount = Engines * Video.VisibleLines;
    private const int HwCompLineBufferBytes = HwCompLineCount * 48; // 384 * 12 uints = 18,432 bytes
    private const int HwCompMarginBgBytes = Engines * Video.VisibleLines * 4 * HwCompMarginColsTotal * sizeof(uint); // 1,179,648 bytes
    private const uint HwCompTransparent = 0xFFFFFFFFu;
    private const int HwCompPageShift = 14;
    private const int HwCompPagesPerArea = 32; // Max area 0 = 512 KB

    [StructLayout(LayoutKind.Sequential)]
    private struct HwCompLineInfo
    {
        public uint DispCnt;        // hiddenLayers << 8 already masked out
        public uint Bg01Cnt;        // bg0Cnt | (bg1Cnt << 16)
        public uint Bg23Cnt;        // bg2Cnt | (bg3Cnt << 16)
        public uint BldCntAlpha;    // bldcnt | (bldalpha << 16)
        public uint BldYMaster;     // bldy | (masterBright << 16)
        public uint Win01H;         // win0h | (win1h << 16)
        public uint WinInOut;       // winin | (winout << 16)
        public uint ActiveWinBg0H;  // (activeWindows & 0xFFFF) | ((bg0Hofs & 0xFFFF) << 16)
        public uint BackdropPowcnt; // backdropBgr555 | ((powcnt1 & 0xFFFF) << 16)
        public uint MarginWin0;
        public uint MarginWin1;
        public uint BgKinds;        // 4 x 4-bit BackgroundKind for BG 0..3
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HwCompPushConstants
    {
        public uint Scale;
        public uint Margin;
        public uint Sizing;
        public uint Scale3D;
        public uint HasMarginBg;
        public uint DebugFlags;
        public uint Width3D;
        public uint Lines3D;
    }

    private bool _hwCompAvailable;

    private Buffer _hwCompLineBuffer;
    private DeviceMemory _hwCompLineMemory;
    private HwCompLineInfo* _hwCompLinePtr;

    private Buffer _hwCompMarginBgBuffer;
    private DeviceMemory _hwCompMarginBgMemory;
    private uint* _hwCompMarginBgPtr;

    private DescriptorPool _hwCompDescriptorPool;
    private DescriptorSetLayout _hwResolveSetLayout;
    private DescriptorSetLayout _hwCompositeSetLayout;
    private DescriptorSet _hwResolveSet;
    private DescriptorSet _hwCompositeSet;
    private PipelineLayout _hwResolveLayout;
    private PipelineLayout _hwCompositeLayout;

    private RenderPass _hwResolveRenderPass;
    private RenderPass _hwCompositeRenderPass;

    private Image _hwResolveRt0;
    private DeviceMemory _hwResolveRt0Memory;
    private ImageView _hwResolveRt0View;
    private Image _hwResolveRt1;
    private DeviceMemory _hwResolveRt1Memory;
    private ImageView _hwResolveRt1View;
    private Framebuffer _hwResolveFramebuffer;
    private uint _hwResolveWidth;
    private uint _hwResolveHeight;

    private Framebuffer _hwCompositeFramebuffer;

    private Pipeline _hwResolvePipeline;
    private Pipeline _hwCompositePipeline;

    // Scratch tables for CPU margin BG decoding (used only when SuppliedColumns != 0).
    private readonly int[] _hwCompBgPages = new int[4 * HwCompPagesPerArea]; // areas 0,1,4,5 mapped to slots 0,1,2,3
    private readonly uint[] _hwCompAreaStarts = new uint[4 * 9];
    private readonly bool[] _hwCompAreaOverlap = new bool[4];
    private readonly byte[] _hwCompVramCnt = new byte[9];

    private void CreateHwCompositeResources()
    {
        try
        {
            if (!_hw3dAvailable || !_hasBgPlaneBuffer || !_hasObjPlaneBuffer)
            {
                Log("HwComposite skipped: requires Hw3D, bgPlane, and objPlane");
                return;
            }

            long start = Stopwatch.GetTimestamp();

            _hwCompLineBuffer = CreateBuffer(HwCompLineBufferBytes, BufferUsageFlags.StorageBufferBit,
                MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, out _hwCompLineMemory);
            void* lineMapped;
            VulkanDevice.Check(_vulkan.Api.MapMemory(_vulkan.Device, _hwCompLineMemory, 0, HwCompLineBufferBytes, 0, &lineMapped), "vkMapMemory(hwcomp lines)");
            _hwCompLinePtr = (HwCompLineInfo*)lineMapped;

            _hwCompMarginBgBuffer = CreateBuffer(HwCompMarginBgBytes, BufferUsageFlags.StorageBufferBit,
                MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, out _hwCompMarginBgMemory);
            void* marginMapped;
            VulkanDevice.Check(_vulkan.Api.MapMemory(_vulkan.Device, _hwCompMarginBgMemory, 0, HwCompMarginBgBytes, 0, &marginMapped), "vkMapMemory(hwcomp marginBg)");
            _hwCompMarginBgPtr = (uint*)marginMapped;

            // Resolve descriptor set layout: 4 storage buffers (lineInfo, bgPlanes, objPlane, marginBg).
            var resolveBindings = stackalloc DescriptorSetLayoutBinding[4];
            for (uint i = 0; i < 4; i++)
            {
                resolveBindings[i] = new DescriptorSetLayoutBinding
                {
                    Binding = i,
                    DescriptorType = DescriptorType.StorageBuffer,
                    DescriptorCount = 1,
                    StageFlags = ShaderStageFlags.FragmentBit,
                };
            }
            var resolveSetLayoutInfo = new DescriptorSetLayoutCreateInfo
            {
                SType = StructureType.DescriptorSetLayoutCreateInfo,
                BindingCount = 4,
                PBindings = resolveBindings,
            };
            VulkanDevice.Check(_vulkan.Api.CreateDescriptorSetLayout(_vulkan.Device, in resolveSetLayoutInfo, null, out _hwResolveSetLayout), "vkCreateDescriptorSetLayout(hwresolve)");

            // Composite descriptor set layout: 5 sampled images (rt0, rt1, hw3d[0..2]) + 1 storage buffer (lineInfo).
            var compBindings = stackalloc DescriptorSetLayoutBinding[6];
            for (uint i = 0; i < 5; i++)
            {
                compBindings[i] = new DescriptorSetLayoutBinding
                {
                    Binding = i,
                    DescriptorType = DescriptorType.SampledImage,
                    DescriptorCount = 1,
                    StageFlags = ShaderStageFlags.FragmentBit,
                };
            }
            compBindings[5] = new DescriptorSetLayoutBinding
            {
                Binding = 5,
                DescriptorType = DescriptorType.StorageBuffer,
                DescriptorCount = 1,
                StageFlags = ShaderStageFlags.FragmentBit,
            };
            var compSetLayoutInfo = new DescriptorSetLayoutCreateInfo
            {
                SType = StructureType.DescriptorSetLayoutCreateInfo,
                BindingCount = 6,
                PBindings = compBindings,
            };
            VulkanDevice.Check(_vulkan.Api.CreateDescriptorSetLayout(_vulkan.Device, in compSetLayoutInfo, null, out _hwCompositeSetLayout), "vkCreateDescriptorSetLayout(hwcomposite)");

            var poolSizes = stackalloc DescriptorPoolSize[2];
            poolSizes[0] = new DescriptorPoolSize { Type = DescriptorType.StorageBuffer, DescriptorCount = 5 };
            poolSizes[1] = new DescriptorPoolSize { Type = DescriptorType.SampledImage, DescriptorCount = 5 };
            var poolInfo = new DescriptorPoolCreateInfo
            {
                SType = StructureType.DescriptorPoolCreateInfo,
                MaxSets = 2,
                PoolSizeCount = 2,
                PPoolSizes = poolSizes,
            };
            VulkanDevice.Check(_vulkan.Api.CreateDescriptorPool(_vulkan.Device, in poolInfo, null, out _hwCompDescriptorPool), "vkCreateDescriptorPool(hwcomp)");

            var setLayouts = stackalloc DescriptorSetLayout[2] { _hwResolveSetLayout, _hwCompositeSetLayout };
            var sets = stackalloc DescriptorSet[2];
            var allocInfo = new DescriptorSetAllocateInfo
            {
                SType = StructureType.DescriptorSetAllocateInfo,
                DescriptorPool = _hwCompDescriptorPool,
                DescriptorSetCount = 2,
                PSetLayouts = setLayouts,
            };
            VulkanDevice.Check(_vulkan.Api.AllocateDescriptorSets(_vulkan.Device, in allocInfo, sets), "vkAllocateDescriptorSets(hwcomp)");
            _hwResolveSet = sets[0];
            _hwCompositeSet = sets[1];

            // Write static resolve SSBO descriptors.
            var bufInfos = stackalloc DescriptorBufferInfo[5];
            bufInfos[0] = new DescriptorBufferInfo { Buffer = _hwCompLineBuffer, Offset = 0, Range = Vk.WholeSize };
            bufInfos[1] = new DescriptorBufferInfo { Buffer = _bgPlaneBuffer, Offset = 0, Range = Vk.WholeSize };
            bufInfos[2] = new DescriptorBufferInfo { Buffer = _objPlaneBuffer, Offset = 0, Range = Vk.WholeSize };
            bufInfos[3] = new DescriptorBufferInfo { Buffer = _hwCompMarginBgBuffer, Offset = 0, Range = Vk.WholeSize };
            bufInfos[4] = new DescriptorBufferInfo { Buffer = _hwCompLineBuffer, Offset = 0, Range = Vk.WholeSize };

            var writes = stackalloc WriteDescriptorSet[5];
            for (int i = 0; i < 4; i++)
            {
                writes[i] = new WriteDescriptorSet
                {
                    SType = StructureType.WriteDescriptorSet,
                    DstSet = _hwResolveSet,
                    DstBinding = (uint)i,
                    DescriptorCount = 1,
                    DescriptorType = DescriptorType.StorageBuffer,
                    PBufferInfo = &bufInfos[i],
                };
            }
            writes[4] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _hwCompositeSet,
                DstBinding = 5,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &bufInfos[4],
            };
            _vulkan.Api.UpdateDescriptorSets(_vulkan.Device, 5, writes, 0, null);

            // Pipeline layouts (32-byte push constants in Fragment stage).
            var pushRange = new PushConstantRange
            {
                StageFlags = ShaderStageFlags.FragmentBit,
                Offset = 0,
                Size = (uint)sizeof(HwCompPushConstants),
            };
            DescriptorSetLayout resLayoutLocal = _hwResolveSetLayout;
            var resPipeLayoutInfo = new PipelineLayoutCreateInfo
            {
                SType = StructureType.PipelineLayoutCreateInfo,
                SetLayoutCount = 1,
                PSetLayouts = &resLayoutLocal,
                PushConstantRangeCount = 1,
                PPushConstantRanges = &pushRange,
            };
            VulkanDevice.Check(_vulkan.Api.CreatePipelineLayout(_vulkan.Device, in resPipeLayoutInfo, null, out _hwResolveLayout), "vkCreatePipelineLayout(hwresolve)");

            DescriptorSetLayout compLayoutLocal = _hwCompositeSetLayout;
            var compPipeLayoutInfo = new PipelineLayoutCreateInfo
            {
                SType = StructureType.PipelineLayoutCreateInfo,
                SetLayoutCount = 1,
                PSetLayouts = &compLayoutLocal,
                PushConstantRangeCount = 1,
                PPushConstantRanges = &pushRange,
            };
            VulkanDevice.Check(_vulkan.Api.CreatePipelineLayout(_vulkan.Device, in compPipeLayoutInfo, null, out _hwCompositeLayout), "vkCreatePipelineLayout(hwcomposite)");

            // Pass A RenderPass: 2 MRT R8G8B8A8Unorm attachments -> ShaderReadOnlyOptimal.
            var resAtt = stackalloc AttachmentDescription[2];
            for (int i = 0; i < 2; i++)
            {
                resAtt[i] = new AttachmentDescription
                {
                    Format = Format.R8G8B8A8Unorm,
                    Samples = SampleCountFlags.Count1Bit,
                    LoadOp = AttachmentLoadOp.DontCare,
                    StoreOp = AttachmentStoreOp.Store,
                    StencilLoadOp = AttachmentLoadOp.DontCare,
                    StencilStoreOp = AttachmentStoreOp.DontCare,
                    InitialLayout = ImageLayout.Undefined,
                    FinalLayout = ImageLayout.ShaderReadOnlyOptimal,
                };
            }
            var resRefs = stackalloc AttachmentReference[2];
            resRefs[0] = new AttachmentReference { Attachment = 0, Layout = ImageLayout.ColorAttachmentOptimal };
            resRefs[1] = new AttachmentReference { Attachment = 1, Layout = ImageLayout.ColorAttachmentOptimal };
            var resSubpass = new SubpassDescription
            {
                PipelineBindPoint = PipelineBindPoint.Graphics,
                ColorAttachmentCount = 2,
                PColorAttachments = resRefs,
            };
            var resDeps = stackalloc SubpassDependency[2];
            resDeps[0] = new SubpassDependency
            {
                SrcSubpass = uint.MaxValue,
                DstSubpass = 0,
                SrcStageMask = PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.ColorAttachmentOutputBit,
                DstStageMask = PipelineStageFlags.ColorAttachmentOutputBit,
                SrcAccessMask = AccessFlags.ShaderReadBit | AccessFlags.ColorAttachmentWriteBit,
                DstAccessMask = AccessFlags.ColorAttachmentWriteBit,
            };
            resDeps[1] = new SubpassDependency
            {
                SrcSubpass = 0,
                DstSubpass = uint.MaxValue,
                SrcStageMask = PipelineStageFlags.ColorAttachmentOutputBit,
                DstStageMask = PipelineStageFlags.FragmentShaderBit,
                SrcAccessMask = AccessFlags.ColorAttachmentWriteBit,
                DstAccessMask = AccessFlags.ShaderReadBit,
            };
            var resRpInfo = new RenderPassCreateInfo
            {
                SType = StructureType.RenderPassCreateInfo,
                AttachmentCount = 2,
                PAttachments = resAtt,
                SubpassCount = 1,
                PSubpasses = &resSubpass,
                DependencyCount = 2,
                PDependencies = resDeps,
            };
            VulkanDevice.Check(_vulkan.Api.CreateRenderPass(_vulkan.Device, in resRpInfo, null, out _hwResolveRenderPass), "vkCreateRenderPass(hwresolve)");

            // Pass B RenderPass: 1 R8G8B8A8Unorm attachment (_output) -> TransferSrcOptimal.
            var compAtt = new AttachmentDescription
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
            var compRef = new AttachmentReference { Attachment = 0, Layout = ImageLayout.ColorAttachmentOptimal };
            var compSubpass = new SubpassDescription
            {
                PipelineBindPoint = PipelineBindPoint.Graphics,
                ColorAttachmentCount = 1,
                PColorAttachments = &compRef,
            };
            var compDeps = stackalloc SubpassDependency[2];
            compDeps[0] = new SubpassDependency
            {
                SrcSubpass = uint.MaxValue,
                DstSubpass = 0,
                SrcStageMask = PipelineStageFlags.TransferBit | PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.ColorAttachmentOutputBit,
                DstStageMask = PipelineStageFlags.ColorAttachmentOutputBit,
                SrcAccessMask = AccessFlags.TransferReadBit | AccessFlags.ShaderWriteBit | AccessFlags.ColorAttachmentWriteBit,
                DstAccessMask = AccessFlags.ColorAttachmentWriteBit,
            };
            compDeps[1] = new SubpassDependency
            {
                SrcSubpass = 0,
                DstSubpass = uint.MaxValue,
                SrcStageMask = PipelineStageFlags.ColorAttachmentOutputBit,
                DstStageMask = PipelineStageFlags.TransferBit | PipelineStageFlags.ComputeShaderBit,
                SrcAccessMask = AccessFlags.ColorAttachmentWriteBit,
                DstAccessMask = AccessFlags.TransferReadBit | AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit,
            };
            var compRpInfo = new RenderPassCreateInfo
            {
                SType = StructureType.RenderPassCreateInfo,
                AttachmentCount = 1,
                PAttachments = &compAtt,
                SubpassCount = 1,
                PSubpasses = &compSubpass,
                DependencyCount = 2,
                PDependencies = compDeps,
            };
            VulkanDevice.Check(_vulkan.Api.CreateRenderPass(_vulkan.Device, in compRpInfo, null, out _hwCompositeRenderPass), "vkCreateRenderPass(hwcomposite)");

            _hwResolvePipeline = CreateFullscreenGraphicsPipeline("Hw3DPackVert", "HwResolve2DFrag", _hwResolveLayout, _hwResolveRenderPass, 2, "HwResolve2D");
            _hwCompositePipeline = CreateFullscreenGraphicsPipeline("Hw3DPackVert", "HwCompositeFrag", _hwCompositeLayout, _hwCompositeRenderPass, 1, "HwComposite");

            _hwCompAvailable = true;
            UpdateHwCompositeHw3DDescriptors();
            SavePipelineCache();
            Log($"HwComposite graphics pipelines ready ({(Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency:F1} ms)");
        }
        catch (Exception e)
        {
            _hwCompAvailable = false;
            Log($"HwComposite init failed (fallback to Compute composite): {e.Message}");
        }
    }

    private Pipeline CreateFullscreenGraphicsPipeline(string vertEntry, string fragEntry, PipelineLayout layout, RenderPass renderPass, uint colorAttachmentCount, string label)
    {
        var vert = LoadHw3DShaderModule(vertEntry);
        var frag = LoadHw3DShaderModule(fragEntry);
        try
        {
            var vertexInput = new PipelineVertexInputStateCreateInfo { SType = StructureType.PipelineVertexInputStateCreateInfo };
            var inputAssembly = new PipelineInputAssemblyStateCreateInfo
            {
                SType = StructureType.PipelineInputAssemblyStateCreateInfo,
                Topology = PrimitiveTopology.TriangleList,
                PrimitiveRestartEnable = false,
            };
            var viewport = new Viewport { X = 0, Y = 0, Width = Width, Height = Height, MinDepth = 0, MaxDepth = 1 };
            var scissor = new Rect2D { Offset = new Offset2D(0, 0), Extent = new Extent2D(Width, Height) };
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
            var blendAttachments = stackalloc PipelineColorBlendAttachmentState[2];
            for (int i = 0; i < (int)colorAttachmentCount; i++)
            {
                blendAttachments[i] = new PipelineColorBlendAttachmentState
                {
                    BlendEnable = false,
                    ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit | ColorComponentFlags.BBit | ColorComponentFlags.ABit,
                };
            }
            var colorBlend = new PipelineColorBlendStateCreateInfo
            {
                SType = StructureType.PipelineColorBlendStateCreateInfo,
                AttachmentCount = colorAttachmentCount,
                PAttachments = blendAttachments,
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
                var dynamicStates = stackalloc DynamicState[2] { DynamicState.Viewport, DynamicState.Scissor };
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
                    Layout = layout,
                    RenderPass = renderPass,
                    Subpass = 0,
                };
                var result = _vulkan.Api.CreateGraphicsPipelines(_vulkan.Device, _pipelineCache, 1, in pipelineInfo, null, out var pipeline);
                if (result != Result.Success)
                {
                    throw new InvalidOperationException($"vkCreateGraphicsPipelines failed for {label}: {result}");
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

    private void UpdateHwCompositeHw3DDescriptors()
    {
        if (!_hwCompAvailable)
        {
            return;
        }

        var infos = stackalloc DescriptorImageInfo[Hw3DWindowCount];
        var writes = stackalloc WriteDescriptorSet[Hw3DWindowCount];
        for (int w = 0; w < Hw3DWindowCount; w++)
        {
            infos[w] = new DescriptorImageInfo
            {
                ImageView = _hw3dColorView[w],
                ImageLayout = ImageLayout.ShaderReadOnlyOptimal,
            };
            writes[w] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _hwCompositeSet,
                DstBinding = (uint)(2 + w),
                DescriptorCount = 1,
                DescriptorType = DescriptorType.SampledImage,
                PImageInfo = &infos[w],
            };
        }
        _vulkan.Api.UpdateDescriptorSets(_vulkan.Device, Hw3DWindowCount, writes, 0, null);
    }

    private void EnsureHwResolveTargets(uint nativeW, uint nativeH)
    {
        if (nativeW == _hwResolveWidth && nativeH == _hwResolveHeight && _hwResolveFramebuffer.Handle != 0)
        {
            return;
        }

        DestroyHwResolveTargets();

        CreateHw3DImage(nativeW, nativeH, Format.R8G8B8A8Unorm,
            ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.SampledBit,
            ImageAspectFlags.ColorBit, out _hwResolveRt0, out _hwResolveRt0Memory, out _hwResolveRt0View);
        CreateHw3DImage(nativeW, nativeH, Format.R8G8B8A8Unorm,
            ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.SampledBit,
            ImageAspectFlags.ColorBit, out _hwResolveRt1, out _hwResolveRt1Memory, out _hwResolveRt1View);

        var views = stackalloc ImageView[2] { _hwResolveRt0View, _hwResolveRt1View };
        var fbInfo = new FramebufferCreateInfo
        {
            SType = StructureType.FramebufferCreateInfo,
            RenderPass = _hwResolveRenderPass,
            AttachmentCount = 2,
            PAttachments = views,
            Width = nativeW,
            Height = nativeH,
            Layers = 1,
        };
        VulkanDevice.Check(_vulkan.Api.CreateFramebuffer(_vulkan.Device, in fbInfo, null, out _hwResolveFramebuffer), "vkCreateFramebuffer(hwresolve)");

        var imgInfos = stackalloc DescriptorImageInfo[2];
        imgInfos[0] = new DescriptorImageInfo { ImageView = _hwResolveRt0View, ImageLayout = ImageLayout.ShaderReadOnlyOptimal };
        imgInfos[1] = new DescriptorImageInfo { ImageView = _hwResolveRt1View, ImageLayout = ImageLayout.ShaderReadOnlyOptimal };
        var writes = stackalloc WriteDescriptorSet[2];
        for (int i = 0; i < 2; i++)
        {
            writes[i] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _hwCompositeSet,
                DstBinding = (uint)i,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.SampledImage,
                PImageInfo = &imgInfos[i],
            };
        }
        _vulkan.Api.UpdateDescriptorSets(_vulkan.Device, 2, writes, 0, null);

        _hwResolveWidth = nativeW;
        _hwResolveHeight = nativeH;
    }

    private void DestroyHwResolveTargets()
    {
        if (_hwResolveFramebuffer.Handle != 0) { _vulkan.Api.DestroyFramebuffer(_vulkan.Device, _hwResolveFramebuffer, null); _hwResolveFramebuffer = default; }
        if (_hwResolveRt0View.Handle != 0) { _vulkan.Api.DestroyImageView(_vulkan.Device, _hwResolveRt0View, null); _hwResolveRt0View = default; }
        if (_hwResolveRt1View.Handle != 0) { _vulkan.Api.DestroyImageView(_vulkan.Device, _hwResolveRt1View, null); _hwResolveRt1View = default; }
        if (_hwResolveRt0.Handle != 0) { _vulkan.Api.DestroyImage(_vulkan.Device, _hwResolveRt0, null); _hwResolveRt0 = default; }
        if (_hwResolveRt1.Handle != 0) { _vulkan.Api.DestroyImage(_vulkan.Device, _hwResolveRt1, null); _hwResolveRt1 = default; }
        if (_hwResolveRt0Memory.Handle != 0) { _vulkan.Api.FreeMemory(_vulkan.Device, _hwResolveRt0Memory, null); _hwResolveRt0Memory = default; }
        if (_hwResolveRt1Memory.Handle != 0) { _vulkan.Api.FreeMemory(_vulkan.Device, _hwResolveRt1Memory, null); _hwResolveRt1Memory = default; }
        _hwResolveWidth = 0;
        _hwResolveHeight = 0;
    }

    private void RecreateHwCompositeOutputFramebuffer()
    {
        DestroyHwCompositeOutputFramebuffer();
        if (!_hwCompAvailable || _outputView.Handle == 0 || _outputWidth == 0 || _outputHeight == 0)
        {
            return;
        }

        ImageView viewLocal = _outputView;
        var fbInfo = new FramebufferCreateInfo
        {
            SType = StructureType.FramebufferCreateInfo,
            RenderPass = _hwCompositeRenderPass,
            AttachmentCount = 1,
            PAttachments = &viewLocal,
            Width = _outputWidth,
            Height = _outputHeight,
            Layers = 1,
        };
        VulkanDevice.Check(_vulkan.Api.CreateFramebuffer(_vulkan.Device, in fbInfo, null, out _hwCompositeFramebuffer), "vkCreateFramebuffer(hwcomposite)");
    }

    private void DestroyHwCompositeOutputFramebuffer()
    {
        if (_hwCompositeFramebuffer.Handle != 0)
        {
            _vulkan.Api.DestroyFramebuffer(_vulkan.Device, _hwCompositeFramebuffer, null);
            _hwCompositeFramebuffer = default;
        }
    }

    private void DestroyHwCompositeResources()
    {
        DestroyHwCompositeOutputFramebuffer();
        DestroyHwResolveTargets();

        if (_hwCompLinePtr != null) { _vulkan.Api.UnmapMemory(_vulkan.Device, _hwCompLineMemory); _hwCompLinePtr = null; }
        if (_hwCompMarginBgPtr != null) { _vulkan.Api.UnmapMemory(_vulkan.Device, _hwCompMarginBgMemory); _hwCompMarginBgPtr = null; }

        if (_hwCompLineBuffer.Handle != 0) { _vulkan.Api.DestroyBuffer(_vulkan.Device, _hwCompLineBuffer, null); _hwCompLineBuffer = default; }
        if (_hwCompLineMemory.Handle != 0) { _vulkan.Api.FreeMemory(_vulkan.Device, _hwCompLineMemory, null); _hwCompLineMemory = default; }
        if (_hwCompMarginBgBuffer.Handle != 0) { _vulkan.Api.DestroyBuffer(_vulkan.Device, _hwCompMarginBgBuffer, null); _hwCompMarginBgBuffer = default; }
        if (_hwCompMarginBgMemory.Handle != 0) { _vulkan.Api.FreeMemory(_vulkan.Device, _hwCompMarginBgMemory, null); _hwCompMarginBgMemory = default; }

        if (_hwResolvePipeline.Handle != 0) { _vulkan.Api.DestroyPipeline(_vulkan.Device, _hwResolvePipeline, null); _hwResolvePipeline = default; }
        if (_hwCompositePipeline.Handle != 0) { _vulkan.Api.DestroyPipeline(_vulkan.Device, _hwCompositePipeline, null); _hwCompositePipeline = default; }
        if (_hwResolveRenderPass.Handle != 0) { _vulkan.Api.DestroyRenderPass(_vulkan.Device, _hwResolveRenderPass, null); _hwResolveRenderPass = default; }
        if (_hwCompositeRenderPass.Handle != 0) { _vulkan.Api.DestroyRenderPass(_vulkan.Device, _hwCompositeRenderPass, null); _hwCompositeRenderPass = default; }
        if (_hwResolveLayout.Handle != 0) { _vulkan.Api.DestroyPipelineLayout(_vulkan.Device, _hwResolveLayout, null); _hwResolveLayout = default; }
        if (_hwCompositeLayout.Handle != 0) { _vulkan.Api.DestroyPipelineLayout(_vulkan.Device, _hwCompositeLayout, null); _hwCompositeLayout = default; }
        if (_hwCompDescriptorPool.Handle != 0) { _vulkan.Api.DestroyDescriptorPool(_vulkan.Device, _hwCompDescriptorPool, null); _hwCompDescriptorPool = default; }
        if (_hwResolveSetLayout.Handle != 0) { _vulkan.Api.DestroyDescriptorSetLayout(_vulkan.Device, _hwResolveSetLayout, null); _hwResolveSetLayout = default; }
        if (_hwCompositeSetLayout.Handle != 0) { _vulkan.Api.DestroyDescriptorSetLayout(_vulkan.Device, _hwCompositeSetLayout, null); _hwCompositeSetLayout = default; }

        _hwCompAvailable = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ComputeBackgroundKind(uint dispcnt, int engine, int bg)
    {
        uint mode = dispcnt & 7u;
        if (bg == 0 && engine == 0 && ((dispcnt & 0x08u) != 0u || mode == 6u))
        {
            return 5u; // Kind3D
        }
        return mode switch
        {
            0u => 1u,
            1u => bg == 3 ? 2u : 1u,
            2u => bg >= 2 ? 2u : 1u,
            3u => bg == 3 ? 3u : 1u,
            4u => bg == 3 ? 3u : (bg == 2 ? 2u : 1u),
            5u => bg >= 2 ? 3u : 1u,
            6u => bg == 2 ? 4u : 0u,
            _ => 0u,
        };
    }

    private bool PrepareHwCompositeInputs(DrawParameters parameters, out uint hasMarginBgMask)
    {
        hasMarginBgMask = 0u;
        if (!_hwCompAvailable || _hwCompLinePtr == null || _hwCompMarginBgPtr == null || _hwCompositeFramebuffer.Handle == 0)
        {
            return false;
        }

        if (parameters.Margin > HwCompMaxMargin ||
            parameters.Sizing is not ((uint)ScreenSizing.Even or (uint)ScreenSizing.TopOnly or (uint)ScreenSizing.BottomOnly))
        {
            return false;
        }

        uint covered0 = ReadFrameU32(InsetsOffset + 3 * sizeof(uint));
        uint covered1 = ReadFrameU32(InsetsOffset + 4 * sizeof(uint));
        if ((covered0 | covered1) != 0u)
        {
            return false;
        }

        uint hidden0 = ReadFrameU32(InsetsOffset + 1 * sizeof(uint)) & 0x1Fu;
        uint hidden1 = ReadFrameU32(InsetsOffset + 2 * sizeof(uint)) & 0x1Fu;

        const int lineStride = VideoFrame.WordsPerLine * sizeof(uint);
        const int engineStride = 33 * sizeof(uint);
        int copiesByteOffset = (int)(ReadFrameU32(CopiesStartOffset) * sizeof(uint));

        uint lastLayout = uint.MaxValue;
        ushort palCopy0 = 0;
        ushort palCopy1 = 0;
        uint backdrop0 = 0u;
        uint backdrop1 = 0u;
        uint lastPalWord0 = uint.MaxValue;
        uint lastPalWord1 = uint.MaxValue;

        for (int line = 0; line < Video.VisibleLines; line++)
        {
            int lineByte = line * lineStride;
            uint powcnt1 = ReadFrameU32(lineByte + 69 * sizeof(uint)) & 0xFFFFu;
            uint layout = ReadFrameU32(LayoutOfLineOffset + line * sizeof(uint));
            if (layout != lastLayout)
            {
                lastLayout = layout;
                int layoutBase = LayoutsOffset + (int)(layout * LayoutSize);
                palCopy0 = ReadFrameU16(layoutBase + VideoFrame.PalettesKilobyte * sizeof(ushort));
                palCopy1 = ReadFrameU16(layoutBase + (VideoFrame.PalettesKilobyte + 1) * sizeof(ushort));
                uint pw0 = ReadFrameU16(copiesByteOffset + (palCopy0 << 10)) & 0x7FFFu;
                uint pw1 = ReadFrameU16(copiesByteOffset + (palCopy1 << 10)) & 0x7FFFu;
                backdrop0 = pw0;
                backdrop1 = pw1;
                lastPalWord0 = palCopy0;
                lastPalWord1 = palCopy1;
            }
            else if (palCopy0 != lastPalWord0 || palCopy1 != lastPalWord1)
            {
                backdrop0 = ReadFrameU16(copiesByteOffset + (palCopy0 << 10)) & 0x7FFFu;
                backdrop1 = ReadFrameU16(copiesByteOffset + (palCopy1 << 10)) & 0x7FFFu;
            }

            for (int engine = 0; engine < Engines; engine++)
            {
                int engByte = lineByte + engine * engineStride;
                uint rawDispcnt = ReadFrameU32(engByte);
                if (((rawDispcnt >> 16) & 3u) == 2u)
                {
                    return false; // VRAMDisplayColor fallback
                }

                uint hidden = engine == 0 ? hidden0 : hidden1;
                uint bgKinds = 0u;
                for (int bg = 0; bg < 4; bg++)
                {
                    bgKinds |= ComputeBackgroundKind(rawDispcnt, engine, bg) << (bg * 4);
                }

                uint activeWin = ReadFrameU32(engByte + 32 * sizeof(uint)) & 0xFFFFu;
                uint bg0Hofs = ReadFrameU16(engByte + 0x10);
                uint backdrop = engine == 0 ? backdrop0 : backdrop1;
                int mwBase = MarginWindowsOffset + (engine * 2 * Video.VisibleLines + line) * sizeof(uint);

                _hwCompLinePtr[engine * Video.VisibleLines + line] = new HwCompLineInfo
                {
                    DispCnt = rawDispcnt & ~(hidden << 8),
                    Bg01Cnt = ReadFrameU32(engByte + 0x08),
                    Bg23Cnt = ReadFrameU32(engByte + 0x0C),
                    BldCntAlpha = ReadFrameU32(engByte + 0x50),
                    BldYMaster = ReadFrameU16(engByte + 0x54) | ((uint)ReadFrameU16(engByte + 0x6C) << 16),
                    Win01H = ReadFrameU32(engByte + 0x40),
                    WinInOut = ReadFrameU32(engByte + 0x48),
                    ActiveWinBg0H = activeWin | (bg0Hofs << 16),
                    BackdropPowcnt = backdrop | (powcnt1 << 16),
                    MarginWin0 = ReadFrameU32(mwBase),
                    MarginWin1 = ReadFrameU32(mwBase + Video.VisibleLines * sizeof(uint)),
                    BgKinds = bgKinds,
                };
            }
        }

        if (parameters.Margin > 0)
        {
            uint anySupplied = 0u;
            for (int i = 0; i < 8; i++)
            {
                anySupplied |= ReadFrameU32(SuppliedColumnsOffset + i * sizeof(uint));
            }
            if (anySupplied != 0u)
            {
                hasMarginBgMask = DecodeMarginBgs((int)parameters.Margin, copiesByteOffset);
            }
        }

        return true;
    }

    private uint DecodeMarginBgs(int margin, int copiesByteOffset)
    {
        uint mask = 0u;
        const int lineStride = VideoFrame.WordsPerLine * sizeof(uint);
        const int engineStride = 33 * sizeof(uint);
        const uint notMapped = 0xFFFFFFFFu;
        const int marginColsPerSide = FrameMargins.ColumnsPerSide;
        const int marginRows = FrameMargins.Rows;

        Span<uint> supplied = stackalloc uint[8];
        for (int i = 0; i < 8; i++)
        {
            supplied[i] = ReadFrameU32(SuppliedColumnsOffset + i * sizeof(uint));
            if (supplied[i] != 0u)
            {
                mask |= 1u << i;
            }
        }

        uint prevW0 = uint.MaxValue, prevW1 = uint.MaxValue, prevW2 = uint.MaxValue;
        bool hasCache = false;
        int layoutBase = 0;
        uint lastLayout = uint.MaxValue;

        for (int line = 0; line < Video.VisibleLines; line++)
        {
            int lineByte = line * lineStride;
            uint w0 = ReadFrameU32(lineByte + 66 * sizeof(uint));
            uint w1 = ReadFrameU32(lineByte + 67 * sizeof(uint));
            uint w2 = ReadFrameU32(lineByte + 68 * sizeof(uint));
            if (!hasCache || w0 != prevW0 || w1 != prevW1 || w2 != prevW2)
            {
                prevW0 = w0; prevW1 = w1; prevW2 = w2; hasCache = true;
                for (int b = 0; b < 9; b++)
                {
                    _hwCompVramCnt[b] = _renderFrame[lineByte + 66 * sizeof(uint) + b];
                }
                BuildMarginBgPageTables(notMapped);
            }

            uint layout = ReadFrameU32(LayoutOfLineOffset + line * sizeof(uint));
            if (layout != lastLayout)
            {
                lastLayout = layout;
                layoutBase = LayoutsOffset + (int)(layout * LayoutSize);
            }

            for (int engine = 0; engine < Engines; engine++)
            {
                uint engSupplied = supplied[engine * 4] | supplied[engine * 4 + 1] | supplied[engine * 4 + 2] | supplied[engine * 4 + 3];
                if (engSupplied == 0u) continue;

                int engByte = lineByte + engine * engineStride;
                uint dispcnt = ReadFrameU32(engByte);
                int palCopyOff = copiesByteOffset + (ReadFrameU16(layoutBase + (VideoFrame.PalettesKilobyte + engine) * sizeof(ushort)) << 10);
                int bgSlot = engine; // 0 = EngineABG, 1 = EngineBBG
                int extSlot = 2 + engine; // 2 = EngineAExtPal, 3 = EngineBExtPal
                uint bgMask = engine == 0 ? 0x7FFFFu : 0x1FFFFu;
                uint extMask = engine == 0 ? 0x7FFFu : 0x1FFFu;
                bool useExtPal = (dispcnt & (1u << 30)) != 0u;
                uint charDispcntOff = engine == 0 ? ((dispcnt >> 24) & 7u) * 0x10000u : 0u;

                for (int bg = 0; bg < 4; bg++)
                {
                    uint colsMask = supplied[engine * 4 + bg];
                    if (colsMask == 0u) continue;

                    uint* dst = _hwCompMarginBgPtr + ((engine * Video.VisibleLines + line) * 4 + bg) * HwCompMarginColsTotal;
                    uint kind = ComputeBackgroundKind(dispcnt, engine, bg);
                    if (kind != 1u) // Only KindText renders in margins.
                    {
                        new Span<uint>(dst, HwCompMarginColsTotal).Fill(HwCompTransparent);
                        continue;
                    }

                    uint textControl = ReadFrameU16(engByte + 0x08 + bg * 2);
                    uint charBase = ((textControl >> 2) & 0xFu) * 0x4000u + charDispcntOff;
                    int scrollX = ReadFrameU16(engByte + 0x10 + bg * 4) & 0x1FF;
                    int scrollY = ReadFrameU16(engByte + 0x12 + bg * 4) & 0x1FF;
                    int mapY = line + scrollY;
                    int relRow = (mapY >> 3) - (scrollY >> 3);
                    uint ty = (uint)mapY & 7u;
                    bool is8bpp = (textControl & 0x80u) != 0u;
                    uint extSlotIdx = bg < 2 && (textControl & 0x2000u) != 0u ? (uint)(bg + 2) : (uint)bg;
                    int entryBaseIdx = (engine * 4 + bg) * 2 * marginColsPerSide;

                    // Decode left margin [-margin..-1] and right margin [256..256+margin-1].
                    for (int side = 0; side < 2; side++)
                    {
                        int xStart = side == 0 ? -margin : 256;
                        int xEnd = side == 0 ? 0 : 256 + margin;
                        int mColBase = side == 0 ? HwCompMaxMargin : HwCompMaxMargin - 256;
                        for (int x = xStart; x < xEnd; x++)
                        {
                            int mapX = x + scrollX;
                            int relCol = (mapX >> 3) - (scrollX >> 3);
                            uint colIdx = relCol <= 0 ? (uint)(-relCol) : (uint)(relCol - 32) + (uint)marginColsPerSide;
                            uint color = HwCompTransparent;
                            if (colIdx < (uint)(2 * marginColsPerSide) && (colsMask & (1u << (int)colIdx)) != 0u && relRow >= 0 && relRow < marginRows)
                            {
                                uint entry = ReadFrameU16(MarginTilesOffset + ((entryBaseIdx + (int)colIdx) * marginRows + relRow) * sizeof(ushort));
                                uint tx = (uint)mapX & 7u;
                                uint tile = entry & 0x3FFu;
                                uint tileX = (entry & 0x400u) != 0u ? 7u - tx : tx;
                                uint tileY = (entry & 0x800u) != 0u ? 7u - ty : ty;
                                uint pal = entry >> 12;
                                if (is8bpp)
                                {
                                    uint idx = ReadMarginAreaByte(bgSlot, bgMask, charBase + tile * 64u + tileY * 8u + tileX, layoutBase, copiesByteOffset);
                                    if (idx != 0u)
                                    {
                                        color = useExtPal
                                            ? (ReadMarginAreaHalf(extSlot, extMask, (extSlotIdx * 0x1000u + pal * 256u + idx) * 2u, layoutBase, copiesByteOffset) & 0x7FFFu)
                                            : (ReadFrameU16(palCopyOff + (int)(idx << 1)) & 0x7FFFu);
                                    }
                                }
                                else
                                {
                                    uint b = ReadMarginAreaByte(bgSlot, bgMask, charBase + tile * 32u + tileY * 4u + (tileX >> 1), layoutBase, copiesByteOffset);
                                    uint idx = (b >> (int)((tileX & 1u) * 4u)) & 0xFu;
                                    if (idx != 0u)
                                    {
                                        color = ReadFrameU16(palCopyOff + (int)(((pal * 16u) + idx) << 1)) & 0x7FFFu;
                                    }
                                }
                            }
                            dst[x + mColBase] = color;
                        }
                    }
                }
            }
        }
        return mask;
    }

    private void BuildMarginBgPageTables(uint notMapped)
    {
        Array.Fill(_hwCompBgPages, -1);
        Array.Clear(_hwCompAreaOverlap);
        // Slots: 0=Area0(EngineABG, 512K), 1=Area1(EngineBBG, 128K), 2=Area4(ExtPalA, 32K), 3=Area5(ExtPalB, 8K)
        for (int slot = 0; slot < 4; slot++)
        {
            uint areaPages = slot switch { 0 => 32u, 1 => 8u, 2 => 2u, _ => 1u };
            int pageBaseIdx = slot * HwCompPagesPerArea;
            for (int bank = 0; bank < 9; bank++)
            {
                uint start = MarginBankStart(bank, slot, notMapped);
                _hwCompAreaStarts[slot * 9 + bank] = start;
                if (start == notMapped) continue;

                uint firstPage = start >> HwCompPageShift;
                uint pageCount = Math.Max(1u, Hw3DBankSizes[bank] >> HwCompPageShift);
                uint bankOff = Hw3DBankOffsets[bank];
                for (uint p = 0; p < pageCount; p++)
                {
                    uint page = firstPage + p;
                    if (page >= areaPages) break;
                    int idx = pageBaseIdx + (int)page;
                    if (_hwCompBgPages[idx] >= 0) _hwCompAreaOverlap[slot] = true;
                    else _hwCompBgPages[idx] = (int)(bankOff + (p << HwCompPageShift));
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint MarginBankStart(int bank, int slot, uint notMapped)
    {
        byte control = _hwCompVramCnt[bank];
        if ((control & 0x80) == 0) return notMapped;
        int mstMask = bank <= 1 || bank >= 7 ? 3 : 7;
        int mst = control & mstMask;
        uint offset = (uint)((control >> 3) & 3);
        bool isSmall = bank == 5 || bank == 6;
        uint smallOff = 0x4000u * (offset & 1u) + 0x10000u * (offset >> 1);
        return slot switch
        {
            0 => (mst == 1 && bank <= 3) ? 0x20000u * offset
               : (mst == 1 && bank == 4) ? 0u
               : (mst == 1 && isSmall) ? smallOff
               : notMapped,
            1 => (mst == 4 && bank == 2) ? 0u
               : (mst == 1 && bank == 7) ? 0u
               : (mst == 1 && bank == 8) ? 0x8000u
               : notMapped,
            2 => (mst == 4 && bank == 4) ? 0u
               : (mst == 4 && isSmall) ? 0x4000u * (offset & 1u)
               : notMapped,
            3 => (mst == 2 && bank == 7) ? 0u : notMapped,
            _ => notMapped,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ReadMarginAreaWord(int slot, uint areaMask, uint address, int layoutBase, int copiesByteOffset)
    {
        address &= areaMask;
        if (!_hwCompAreaOverlap[slot])
        {
            int pageOff = _hwCompBgPages[slot * HwCompPagesPerArea + (int)(address >> HwCompPageShift)];
            if (pageOff < 0) return 0u;
            uint resolved = (uint)pageOff + (address & 0x3FFCu);
            ushort copy = ReadFrameU16(layoutBase + (int)(resolved >> 10) * sizeof(ushort));
            return ReadFrameU32(copiesByteOffset + (copy << 10) + (int)(resolved & 0x3FCu));
        }

        uint value = 0u;
        int startBase = slot * 9;
        for (int bank = 0; bank < 9; bank++)
        {
            uint start = _hwCompAreaStarts[startBase + bank];
            if (start != 0xFFFFFFFFu && address - start < Hw3DBankSizes[bank])
            {
                uint resolved = Hw3DBankOffsets[bank] + ((address - start) & ~3u);
                ushort copy = ReadFrameU16(layoutBase + (int)(resolved >> 10) * sizeof(ushort));
                value |= ReadFrameU32(copiesByteOffset + (copy << 10) + (int)(resolved & 0x3FCu));
            }
        }
        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ReadMarginAreaByte(int slot, uint areaMask, uint address, int layoutBase, int copiesByteOffset) =>
        (ReadMarginAreaWord(slot, areaMask, address, layoutBase, copiesByteOffset) >> (int)((address & 3u) * 8u)) & 0xFFu;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ReadMarginAreaHalf(int slot, uint areaMask, uint address, int layoutBase, int copiesByteOffset) =>
        (ReadMarginAreaWord(slot, areaMask, address, layoutBase, copiesByteOffset) >> (int)((address & 2u) * 8u)) & 0xFFFFu;

    private void RecordHwCompositePasses(DrawParameters parameters, uint hasMarginBgMask)
    {
        uint scale = Math.Max(parameters.Scale, 1u);
        uint nativeW = (_outputWidth + scale - 1u) / scale;
        uint nativeH = (_outputHeight + scale - 1u) / scale;
        EnsureHwResolveTargets(nativeW, nativeH);

        uint scale3D = parameters.Scale3D < 1u ? 1u : parameters.Scale3D;
        var pc = new HwCompPushConstants
        {
            Scale = scale,
            Margin = parameters.Margin,
            Sizing = parameters.Sizing,
            Scale3D = scale3D,
            HasMarginBg = hasMarginBgMask,
            DebugFlags = FrameRenderer.DebugFlags,
            Width3D = Width * scale3D,
            Lines3D = (uint)Video.VisibleLines * scale3D,
        };

        // Pass A: HwResolve2D at 1x native resolution (MRT: rt0 + rt1).
        var resArea = new Rect2D { Offset = new Offset2D(0, 0), Extent = new Extent2D(nativeW, nativeH) };
        var resViewport = new Viewport { X = 0, Y = 0, Width = nativeW, Height = nativeH, MinDepth = 0, MaxDepth = 1 };
        var resBegin = new RenderPassBeginInfo
        {
            SType = StructureType.RenderPassBeginInfo,
            RenderPass = _hwResolveRenderPass,
            Framebuffer = _hwResolveFramebuffer,
            RenderArea = resArea,
        };
        DescriptorSet resSet = _hwResolveSet;
        _vulkan.Api.CmdBeginRenderPass(_commandBuffer, &resBegin, SubpassContents.Inline);
        _vulkan.Api.CmdSetViewport(_commandBuffer, 0, 1, &resViewport);
        _vulkan.Api.CmdSetScissor(_commandBuffer, 0, 1, &resArea);
        _vulkan.Api.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Graphics, _hwResolvePipeline);
        _vulkan.Api.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _hwResolveLayout, 0, 1, &resSet, 0, null);
        _vulkan.Api.CmdPushConstants(_commandBuffer, _hwResolveLayout, ShaderStageFlags.FragmentBit, 0, (uint)sizeof(HwCompPushConstants), &pc);
        _vulkan.Api.CmdDraw(_commandBuffer, 3, 1, 0, 0);
        _vulkan.Api.CmdEndRenderPass(_commandBuffer);

        // Pass B: HwComposite at full output resolution directly into _output GMEM (FinalLayout = TransferSrcOptimal).
        var compArea = new Rect2D { Offset = new Offset2D(0, 0), Extent = new Extent2D(_outputWidth, _outputHeight) };
        var compViewport = new Viewport { X = 0, Y = 0, Width = _outputWidth, Height = _outputHeight, MinDepth = 0, MaxDepth = 1 };
        var compBegin = new RenderPassBeginInfo
        {
            SType = StructureType.RenderPassBeginInfo,
            RenderPass = _hwCompositeRenderPass,
            Framebuffer = _hwCompositeFramebuffer,
            RenderArea = compArea,
        };
        DescriptorSet compSet = _hwCompositeSet;
        _vulkan.Api.CmdBeginRenderPass(_commandBuffer, &compBegin, SubpassContents.Inline);
        _vulkan.Api.CmdSetViewport(_commandBuffer, 0, 1, &compViewport);
        _vulkan.Api.CmdSetScissor(_commandBuffer, 0, 1, &compArea);
        _vulkan.Api.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Graphics, _hwCompositePipeline);
        _vulkan.Api.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _hwCompositeLayout, 0, 1, &compSet, 0, null);
        _vulkan.Api.CmdPushConstants(_commandBuffer, _hwCompositeLayout, ShaderStageFlags.FragmentBit, 0, (uint)sizeof(HwCompPushConstants), &pc);
        _vulkan.Api.CmdDraw(_commandBuffer, 3, 1, 0, 0);
        _vulkan.Api.CmdEndRenderPass(_commandBuffer);
    }
}

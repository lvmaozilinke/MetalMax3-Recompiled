using System.Diagnostics;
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

    private const int Hw3DWidth = 256;
    private const int Hw3DHeight = 192;
    private const int Hw3DVertexFloats = 10;
    private const int Hw3DVertexBytes = Hw3DVertexFloats * sizeof(float);
    private const int Hw3DVertexCapacity = 16384;
    private const int Hw3DOutputOffsetBytes = 6 * Hw3DWidth * Hw3DHeight * sizeof(uint);

    private PipelineLayout _hw3dLayout;
    private RenderPass _hw3dRenderPass;
    private Framebuffer _hw3dFramebuffer;
    private Image _hw3dColor;
    private DeviceMemory _hw3dColorMemory;
    private ImageView _hw3dColorView;
    private Image _hw3dDepth;
    private DeviceMemory _hw3dDepthMemory;
    private ImageView _hw3dDepthView;
    private Pipeline _hw3dOpaque;
    private Pipeline _hw3dTranslucentNoWrite;
    private Pipeline _hw3dTranslucentWrite;
    private Pipeline _hw3dPack;
    private PipelineLayout _hw3dPackLayout;
    private DescriptorSetLayout _hw3dPackSetLayout;
    private DescriptorPool _hw3dPackPool;
    private DescriptorSet _hw3dPackSet;
    private Sampler _hw3dSampler;
    private Buffer _hw3dVertexBuffer;
    private DeviceMemory _hw3dVertexMemory;
    private float* _hw3dVertices;
    private bool _hw3dAvailable;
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
            var pushRange = new PushConstantRange
            {
                StageFlags = ShaderStageFlags.FragmentBit,
                Offset = 0,
                Size = sizeof(uint),
            };
            var layoutInfo = new PipelineLayoutCreateInfo
            {
                SType = StructureType.PipelineLayoutCreateInfo,
                PushConstantRangeCount = 1,
                PPushConstantRanges = &pushRange,
            };
            VulkanDevice.Check(_vulkan.Api.CreatePipelineLayout(_vulkan.Device, in layoutInfo, null, out _hw3dLayout), "vkCreatePipelineLayout(hw3d)");

            CreateHw3DImage(Format.R8G8B8A8Unorm, ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.StorageBit,
                            ImageAspectFlags.ColorBit, out _hw3dColor, out _hw3dColorMemory, out _hw3dColorView);
            CreateHw3DImage(Format.D32Sfloat, ImageUsageFlags.DepthStencilAttachmentBit,
                            ImageAspectFlags.DepthBit, out _hw3dDepth, out _hw3dDepthMemory, out _hw3dDepthView);

            var colorAttachment = new AttachmentDescription
            {
                Format = Format.R8G8B8A8Unorm,
                Samples = SampleCountFlags.Count1Bit,
                LoadOp = AttachmentLoadOp.Clear,
                StoreOp = AttachmentStoreOp.Store,
                StencilLoadOp = AttachmentLoadOp.DontCare,
                StencilStoreOp = AttachmentStoreOp.DontCare,
                InitialLayout = ImageLayout.Undefined,
                FinalLayout = ImageLayout.ColorAttachmentOptimal,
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
            var dependency = new SubpassDependency
            {
                SrcSubpass = uint.MaxValue,
                DstSubpass = 0,
                SrcStageMask = PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.EarlyFragmentTestsBit,
                DstStageMask = PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.EarlyFragmentTestsBit,
                SrcAccessMask = 0,
                DstAccessMask = AccessFlags.ColorAttachmentWriteBit | AccessFlags.DepthStencilAttachmentWriteBit,
            };
            var renderPassInfo = new RenderPassCreateInfo
            {
                SType = StructureType.RenderPassCreateInfo,
                AttachmentCount = 2,
                PAttachments = attachments,
                SubpassCount = 1,
                PSubpasses = &subpass,
                DependencyCount = 1,
                PDependencies = &dependency,
            };
            VulkanDevice.Check(_vulkan.Api.CreateRenderPass(_vulkan.Device, in renderPassInfo, null, out _hw3dRenderPass), "vkCreateRenderPass(hw3d)");

            var views = stackalloc ImageView[2];
            views[0] = _hw3dColorView;
            views[1] = _hw3dDepthView;
            var framebufferInfo = new FramebufferCreateInfo
            {
                SType = StructureType.FramebufferCreateInfo,
                RenderPass = _hw3dRenderPass,
                AttachmentCount = 2,
                PAttachments = views,
                Width = Hw3DWidth,
                Height = Hw3DHeight,
                Layers = 1,
            };
            VulkanDevice.Check(_vulkan.Api.CreateFramebuffer(_vulkan.Device, in framebufferInfo, null, out _hw3dFramebuffer), "vkCreateFramebuffer(hw3d)");

            long pipeStart = Stopwatch.GetTimestamp();
            _hw3dOpaque = CreateHw3DGraphicsPipeline("Hw3DVert", "Hw3DFrag", nameof(_hw3dOpaque), false, false);
            _hw3dTranslucentNoWrite = CreateHw3DGraphicsPipeline("Hw3DVert", "Hw3DFrag", "translucent-no-write", true, false);
            _hw3dTranslucentWrite = CreateHw3DGraphicsPipeline("Hw3DVert", "Hw3DFrag", "translucent-write", true, true);
            Log($"Hw3D graphics pipelines create: {(Stopwatch.GetTimestamp() - pipeStart) * 1000.0 / Stopwatch.Frequency:F1} ms (color=R8G8B8A8_UNORM depth=D32_SFLOAT)");

            _hw3dVertexBuffer = CreateBuffer(Hw3DVertexCapacity * Hw3DVertexBytes,
                BufferUsageFlags.VertexBufferBit, MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit,
                out _hw3dVertexMemory);
            void* mapped;
            VulkanDevice.Check(_vulkan.Api.MapMemory(_vulkan.Device, _hw3dVertexMemory, 0,
                (ulong)(Hw3DVertexCapacity * Hw3DVertexBytes), 0, &mapped), "vkMapMemory(hw3d vertices)");
            _hw3dVertices = (float*)mapped;
            _hw3dCheckComputeBuffer = CreateBuffer(Hw3DWidth * Hw3DHeight * sizeof(uint),
                BufferUsageFlags.TransferDstBit | BufferUsageFlags.TransferSrcBit,
                MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, out _hw3dCheckComputeMemory);
            _hw3dCheckHwBuffer = CreateBuffer(Hw3DWidth * Hw3DHeight * sizeof(uint),
                BufferUsageFlags.TransferDstBit | BufferUsageFlags.TransferSrcBit,
                MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit, out _hw3dCheckHwMemory);
            void* checkCompute;
            void* checkHw;
            VulkanDevice.Check(_vulkan.Api.MapMemory(_vulkan.Device, _hw3dCheckComputeMemory, 0,
                (ulong)(Hw3DWidth * Hw3DHeight * sizeof(uint)), 0, &checkCompute), "vkMapMemory(hw3d check compute)");
            VulkanDevice.Check(_vulkan.Api.MapMemory(_vulkan.Device, _hw3dCheckHwMemory, 0,
                (ulong)(Hw3DWidth * Hw3DHeight * sizeof(uint)), 0, &checkHw), "vkMapMemory(hw3d check hw)");
            _hw3dCheckComputePtr = (nint)checkCompute;
            _hw3dCheckHwPtr = (nint)checkHw;
            _hw3dAvailable = true;
            Log($"Hw3D resources ready: {Hw3DVertexCapacity} vertices, output {Hw3DWidth}x{Hw3DHeight}, create {(Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency:F1} ms");
        }
        catch (Exception e)
        {
            _hw3dAvailable = false;
            Log($"Hw3D init failed (fallback to compute 3D): {e.Message}");
        }
    }

    private void CreateHw3DImage(Format format, ImageUsageFlags usage, ImageAspectFlags aspect,
        out Image image, out DeviceMemory memory, out ImageView view)
    {
        var imageInfo = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = format,
            Extent = new Extent3D(Hw3DWidth, Hw3DHeight, 1),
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

    private Pipeline CreateHw3DGraphicsPipeline(string vertEntry, string fragEntry, string label, bool blend, bool depthWrite)
    {
        ShaderModule LoadModule(string entry)
        {
            using var stream = typeof(FrameRenderer).Assembly.GetManifestResourceStream($"{entry}.spv")!;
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
                VulkanDevice.Check(_vulkan.Api.CreateShaderModule(_vulkan.Device, in info, null, out var module), "vkCreateShaderModule(hw3d)");
                return module;
            }
        }

        var vert = LoadModule(vertEntry);
        var frag = LoadModule(fragEntry);
        try
        {
            var binding = new VertexInputBindingDescription
            {
                Binding = 0,
                Stride = Hw3DVertexBytes,
                InputRate = VertexInputRate.Vertex,
            };
            var attributes = stackalloc VertexInputAttributeDescription[5];
            attributes[0] = new VertexInputAttributeDescription { Location = 0, Binding = 0, Format = Format.R32G32Sfloat, Offset = 0 };
            attributes[1] = new VertexInputAttributeDescription { Location = 1, Binding = 0, Format = Format.R32Sfloat, Offset = 8 };
            attributes[2] = new VertexInputAttributeDescription { Location = 2, Binding = 0, Format = Format.R32Sfloat, Offset = 12 };
            attributes[3] = new VertexInputAttributeDescription { Location = 3, Binding = 0, Format = Format.R32G32B32A32Sfloat, Offset = 16 };
            attributes[4] = new VertexInputAttributeDescription { Location = 4, Binding = 0, Format = Format.R32G32Sfloat, Offset = 32 };
            var vertexInput = new PipelineVertexInputStateCreateInfo
            {
                SType = StructureType.PipelineVertexInputStateCreateInfo,
                VertexBindingDescriptionCount = 1,
                PVertexBindingDescriptions = &binding,
                VertexAttributeDescriptionCount = 5,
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
                DepthCompareOp = CompareOp.LessOrEqual,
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

    private Pipeline CreateHw3DPackPipeline()
    {
        using var stream = typeof(FrameRenderer).Assembly.GetManifestResourceStream("Hw3DPack.spv")!;
        byte[] code = new byte[stream.Length];
        stream.ReadExactly(code);
        fixed (byte* codePointer = code)
        fixed (byte* pack = "Pack\0"u8)
        {
            var moduleInfo = new ShaderModuleCreateInfo
            {
                SType = StructureType.ShaderModuleCreateInfo,
                CodeSize = (nuint)code.Length,
                PCode = (uint*)codePointer,
            };
            VulkanDevice.Check(_vulkan.Api.CreateShaderModule(_vulkan.Device, in moduleInfo, null, out var module), "vkCreateShaderModule(hw3d pack)");
            try
            {
                var info = new ComputePipelineCreateInfo
                {
                    SType = StructureType.ComputePipelineCreateInfo,
                    Stage = new PipelineShaderStageCreateInfo
                    {
                        SType = StructureType.PipelineShaderStageCreateInfo,
                        Stage = ShaderStageFlags.ComputeBit,
                        Module = module,
                        PName = pack,
                    },
                    Layout = _hw3dPackLayout,
                };
                var result = _vulkan.Api.CreateComputePipelines(_vulkan.Device, _pipelineCache, 1, in info, null, out var pipeline);
                if (result != Result.Success)
                {
                    throw new InvalidOperationException($"vkCreateComputePipelines failed for Hw3DPack: {result}");
                }
                return pipeline;
            }
            finally
            {
                _vulkan.Api.DestroyShaderModule(_vulkan.Device, module, null);
            }
        }
    }

    private void UpdateHw3DPackDescriptor()
    {
        if (!_hw3dAvailable)
        {
            return;
        }

        var imageInfo = new DescriptorImageInfo
        {
            Sampler = _hw3dSampler,
            ImageView = _hw3dColorView,
            ImageLayout = ImageLayout.General,
        };
        var bufferInfo = new DescriptorBufferInfo
        {
            Buffer = _renderingBuffer,
            Offset = 0,
            Range = Vk.WholeSize,
        };
        var writes = stackalloc WriteDescriptorSet[2];
        writes[0] = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = _hw3dPackSet,
            DstBinding = 0,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.StorageImage,
            PImageInfo = &imageInfo,
        };
        writes[1] = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = _hw3dPackSet,
            DstBinding = 1,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.StorageBuffer,
            PBufferInfo = &bufferInfo,
        };
        _vulkan.Api.UpdateDescriptorSets(_vulkan.Device, 2, writes, 0, null);
    }

    private void DestroyHw3DResources()
    {
        if (!_hw3dAvailable)
        {
            return;
        }

        _vulkan.Api.UnmapMemory(_vulkan.Device, _hw3dVertexMemory);
        _vulkan.Api.UnmapMemory(_vulkan.Device, _hw3dCheckComputeMemory);
        _vulkan.Api.UnmapMemory(_vulkan.Device, _hw3dCheckHwMemory);
        _vulkan.Api.DestroyBuffer(_vulkan.Device, _hw3dCheckComputeBuffer, null);
        _vulkan.Api.DestroyBuffer(_vulkan.Device, _hw3dCheckHwBuffer, null);
        _vulkan.Api.FreeMemory(_vulkan.Device, _hw3dCheckComputeMemory, null);
        _vulkan.Api.FreeMemory(_vulkan.Device, _hw3dCheckHwMemory, null);
        _vulkan.Api.DestroyBuffer(_vulkan.Device, _hw3dVertexBuffer, null);
        _vulkan.Api.FreeMemory(_vulkan.Device, _hw3dVertexMemory, null);
        _vulkan.Api.DestroyPipeline(_vulkan.Device, _hw3dOpaque, null);
        _vulkan.Api.DestroyPipeline(_vulkan.Device, _hw3dTranslucentNoWrite, null);
        _vulkan.Api.DestroyPipeline(_vulkan.Device, _hw3dTranslucentWrite, null);
        _vulkan.Api.DestroyFramebuffer(_vulkan.Device, _hw3dFramebuffer, null);
        _vulkan.Api.DestroyRenderPass(_vulkan.Device, _hw3dRenderPass, null);
        _vulkan.Api.DestroyImageView(_vulkan.Device, _hw3dColorView, null);
        _vulkan.Api.DestroyImageView(_vulkan.Device, _hw3dDepthView, null);
        _vulkan.Api.DestroyImage(_vulkan.Device, _hw3dColor, null);
        _vulkan.Api.DestroyImage(_vulkan.Device, _hw3dDepth, null);
        _vulkan.Api.FreeMemory(_vulkan.Device, _hw3dColorMemory, null);
        _vulkan.Api.FreeMemory(_vulkan.Device, _hw3dDepthMemory, null);
        _vulkan.Api.DestroyPipelineLayout(_vulkan.Device, _hw3dLayout, null);
        _hw3dAvailable = false;
    }

    private bool CanUseHw3D(DrawParameters parameters, bool force = false)
    {
        return _hw3dAvailable && (Hw3DEnabled || force) && Scale3D == 1 && parameters.Margin == 0 &&
               (DebugFlags & 16u) == 0 && (DebugSkipMask & 96) == 0;
    }

    private bool TryPackHw3DVertices()
    {
        int polygonCount = _mainPolygonCount + _marginPolygonCount;
        if (polygonCount <= 0)
        {
            return true;
        }

        int opaqueVertices = 0;
        int translucentVertices = 0;
        for (int i = 0; i < polygonCount; i++)
        {
            int polyOffset = _polygonsOffset + i * 55 * sizeof(uint);
            uint header3 = ReadFrameU32(polyOffset + 3 * sizeof(uint));
            int vertexCount = (int)(header3 & 0xFF);
            if (vertexCount < 3)
            {
                continue;
            }

            uint attributes = ReadFrameU32(polyOffset);
            uint alpha = (attributes >> 16) & 0x1F;
            if (alpha == 0)
            {
                alpha = 31;
            }

            int count = (vertexCount - 2) * 3;
            if (alpha < 31)
            {
                translucentVertices += count;
            }
            else
            {
                opaqueVertices += count;
            }
        }

        if (opaqueVertices + translucentVertices > Hw3DVertexCapacity)
        {
            return false;
        }

        int opaqueWrite = 0;
        int translucentWrite = opaqueVertices * Hw3DVertexFloats;
        for (int i = 0; i < polygonCount; i++)
        {
            int polyOffset = _polygonsOffset + i * 55 * sizeof(uint);
            uint header3 = ReadFrameU32(polyOffset + 3 * sizeof(uint));
            int vertexCount = (int)(header3 & 0xFF);
            if (vertexCount < 3)
            {
                continue;
            }

            uint attributes = ReadFrameU32(polyOffset);
            uint alpha = (attributes >> 16) & 0x1F;
            if (alpha == 0)
            {
                alpha = 31;
            }

            int write = alpha < 31 ? translucentWrite : opaqueWrite;
            int step = alpha < 31 ? Hw3DVertexFloats * 3 : Hw3DVertexFloats * 3;
            int vertexBase = polyOffset + 5 * sizeof(uint);
            for (int v = 1; v + 1 < vertexCount; v++)
            {
                WriteHw3DVertex(ref write, vertexBase, 0, alpha);
                WriteHw3DVertex(ref write, vertexBase, v, alpha);
                WriteHw3DVertex(ref write, vertexBase, v + 1, alpha);
            }

            if (alpha < 31)
            {
                translucentWrite = write;
            }
            else
            {
                opaqueWrite = write;
            }
        }

        // Keep the count for the dispatch call.
        _hw3dOpaqueVertexCount = opaqueVertices;
        _hw3dTranslucentVertexCount = translucentVertices;
        return true;
    }

    private int _hw3dOpaqueVertexCount;
    private int _hw3dTranslucentVertexCount;

    private uint ReadFrameU32(int offset)
    {
        return MemoryMarshal.Read<uint>(_frame.AsSpan(offset));
    }

    private void WriteHw3DVertex(ref int write, int vertexBase, int vertex, uint alpha)
    {
        int offset = vertexBase + vertex * 5 * sizeof(uint);
        uint pos = ReadFrameU32(offset);
        int x = (short)(pos & 0xFFFF);
        int y = (int)(pos >> 16);
        float ndcX = x * (2.0f / Hw3DWidth) - 1.0f;
        float ndcY = y * (2.0f / Hw3DHeight) - 1.0f;
        int depth = (int)ReadFrameU32(offset + 4);
        int wValue = (int)ReadFrameU32(offset + 8);
        float w = wValue > 0 ? wValue : 1.0f;
        uint color = ReadFrameU32(offset + 12);
        int r = (int)((color & 0x3FF) >> 3);
        int g = (int)(((color >> 10) & 0x3FF) >> 3);
        int b = (int)(((color >> 20) & 0x3FF) >> 3);
        uint uv = ReadFrameU32(offset + 16);
        int s = (short)(uv & 0xFFFF);
        int t = (short)(uv >> 16);

        _hw3dVertices[write++] = ndcX;
        _hw3dVertices[write++] = ndcY;
        _hw3dVertices[write++] = depth / 16777215.0f;
        _hw3dVertices[write++] = w;
        _hw3dVertices[write++] = r;
        _hw3dVertices[write++] = g;
        _hw3dVertices[write++] = b;
        _hw3dVertices[write++] = alpha;
        _hw3dVertices[write++] = s / 16.0f;
        _hw3dVertices[write++] = t / 16.0f;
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
            int polyOffset = _polygonsOffset + i * 55 * sizeof(uint);
            uint attributes = ReadFrameU32(polyOffset);
            uint texture = ReadFrameU32(polyOffset + 4);
            uint palette = ReadFrameU32(polyOffset + 8);
            uint header3 = ReadFrameU32(polyOffset + 12);
            uint alpha = (attributes >> 16) & 0x1F;
            bool isWireframe = alpha == 0;
            if (alpha == 0)
            {
                alpha = 31;
            }
            if (alpha < 31) translucent++; else opaque++;
            int vc = (int)(header3 & 0xFF);
            if (vc == 3) tri++; else if (vc == 4) quad++; else if (vc > 4) more++;
            if (isWireframe) wire++;
            if ((header3 & (1u << 5)) != 0) dot++;
            if ((header3 & (1u << 6)) != 0) shadowMask++;
            if ((header3 & (1u << 7)) != 0) shadow++;
            int fmt = (int)((texture >> 26) & 7);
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
        Log($"hw3d-stats: polys={polygonCount} opaque={opaque} translucent={translucent} tri={tri} quad={quad} >4={more} wire={wire} dot={dot} shadowMask={shadowMask} shadow={shadow} fmt={string.Join('/', formats)} uniqueTex={unique} estRgbaKB={textureBytes / 1024} disp3dcnt=0x{disp3d:X4}");
    }

    private bool TryRunHw3D(DrawParameters parameters, bool force = false)
    {
        if (!CanUseHw3D(parameters, force))
        {
            return false;
        }

        long packStart = Stopwatch.GetTimestamp();
        if (!TryPackHw3DVertices())
        {
            return false;
        }
        long packEnd = Stopwatch.GetTimestamp();
        _hw3dPackTicks = packEnd - packStart;
        Interlocked.Add(ref s_hw3dPackTicks, _hw3dPackTicks);
        Interlocked.Increment(ref s_hw3dFrames);
        EmitHw3DStats(_mainPolygonCount + _marginPolygonCount);

        if (_hw3dOpaqueVertexCount == 0 && _hw3dTranslucentVertexCount == 0)
        {
            // Still clear the 3D output so stale 3D pixels do not leak through.
        }

        uint clearColorWord = ReadFrameU32(ControlRegistersOffset + 0x20);
        uint clearDepthHalf = MemoryMarshal.Read<ushort>(_frame.AsSpan(ControlRegistersOffset + 0x24));
        uint expandR = (clearColorWord & 0x1F) == 0 ? 0u : ((clearColorWord & 0x1F) * 2 + 1);
        uint expandG = ((clearColorWord >> 5) & 0x1F) == 0 ? 0u : (((clearColorWord >> 5) & 0x1F) * 2 + 1);
        uint expandB = ((clearColorWord >> 10) & 0x1F) == 0 ? 0u : (((clearColorWord >> 10) & 0x1F) * 2 + 1);
        uint clearAlpha = (clearColorWord >> 16) & 0x1F;
        uint clearDepth = (clearDepthHalf & 0x7FFFu) * 0x200u + (((clearDepthHalf & 0x7FFFu) + 1) / 0x8000u) * 0x1FFu;
        _hw3dCheckClearPixel = expandR | (expandG << 8) | (expandB << 16) | (clearAlpha << 24);

        var clearValues = stackalloc ClearValue[2];
        clearValues[0].Color = new ClearColorValue { Float32_0 = expandR / 255.0f, Float32_1 = expandG / 255.0f, Float32_2 = expandB / 255.0f, Float32_3 = clearAlpha / 255.0f };
        clearValues[1].DepthStencil = new ClearDepthStencilValue { Depth = clearDepth / 16777215.0f, Stencil = 0 };
        var renderArea = new Rect2D { Offset = new Offset2D(0, 0), Extent = new Extent2D(Hw3DWidth, Hw3DHeight) };
        var begin = new RenderPassBeginInfo
        {
            SType = StructureType.RenderPassBeginInfo,
            RenderPass = _hw3dRenderPass,
            Framebuffer = _hw3dFramebuffer,
            RenderArea = renderArea,
            ClearValueCount = 2,
            PClearValues = clearValues,
        };
        _vulkan.Api.CmdBeginRenderPass(_commandBuffer, &begin, SubpassContents.Inline);
        Buffer vb = _hw3dVertexBuffer;
        ulong vbOffset = 0;
        _vulkan.Api.CmdBindVertexBuffers(_commandBuffer, 0, 1, &vb, &vbOffset);
        uint mode = (uint)Hw3DDebugMode;
        _vulkan.Api.CmdPushConstants(_commandBuffer, _hw3dLayout, ShaderStageFlags.FragmentBit, 0, sizeof(uint), &mode);
        if (_hw3dOpaqueVertexCount > 0)
        {
            _vulkan.Api.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Graphics, _hw3dOpaque);
            _vulkan.Api.CmdDraw(_commandBuffer, (uint)_hw3dOpaqueVertexCount, 1, 0, 0);
        }
        if (_hw3dTranslucentVertexCount > 0)
        {
            _vulkan.Api.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Graphics, _hw3dTranslucentNoWrite);
            _vulkan.Api.CmdDraw(_commandBuffer, (uint)_hw3dTranslucentVertexCount, 1, (uint)_hw3dOpaqueVertexCount, 0);
        }
        _vulkan.Api.CmdEndRenderPass(_commandBuffer);

        var toTransfer = new ImageMemoryBarrier
        {
            SType = StructureType.ImageMemoryBarrier,
            SrcAccessMask = AccessFlags.ColorAttachmentWriteBit,
            DstAccessMask = AccessFlags.TransferReadBit,
            OldLayout = ImageLayout.ColorAttachmentOptimal,
            NewLayout = ImageLayout.TransferSrcOptimal,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = _hw3dColor,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
        };
        _vulkan.Api.CmdPipelineBarrier(_commandBuffer, PipelineStageFlags.ColorAttachmentOutputBit, PipelineStageFlags.TransferBit, 0, 0, null, 0, null, 1, &toTransfer);
        var region = new BufferImageCopy
        {
            BufferOffset = Hw3DOutputOffsetBytes,
            BufferRowLength = 0,
            BufferImageHeight = 0,
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            ImageOffset = new Offset3D(0, 0, 0),
            ImageExtent = new Extent3D(Hw3DWidth, Hw3DHeight, 1),
        };
        _vulkan.Api.CmdCopyImageToBuffer(_commandBuffer, _hw3dColor, ImageLayout.TransferSrcOptimal, _renderingBuffer, 1, &region);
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
        Interlocked.Increment(ref s_hw3dDrawFrames);
        return true;
    }

    private void CopyOutput3DToStaging(Buffer destination)
    {
        ulong size = Hw3DWidth * Hw3DHeight * sizeof(uint);
        var copy = new BufferCopy(Hw3DOutputOffsetBytes, 0, size);
        _vulkan.Api.CmdCopyBuffer(_commandBuffer, _renderingBuffer, destination, 1, &copy);
    }

    private void CompleteHw3DCheck()
    {
        if (!_hw3dCheckAwaitingReadback)
        {
            return;
        }
        _hw3dCheckAwaitingReadback = false;
        if (_hw3dCheckComputePtr == 0 || _hw3dCheckHwPtr == 0)
        {
            return;
        }

        ReadOnlySpan<uint> compute = new ReadOnlySpan<uint>((void*)_hw3dCheckComputePtr, Hw3DWidth * Hw3DHeight);
        ReadOnlySpan<uint> hw = new ReadOnlySpan<uint>((void*)_hw3dCheckHwPtr, Hw3DWidth * Hw3DHeight);
        uint clear = _hw3dCheckClearPixel;
        int computePixels = 0, hwPixels = 0, intersection = 0, union = 0, nonClearUnion = 0;
        int cMinX = int.MaxValue, cMaxX = -1, cMinY = int.MaxValue, cMaxY = -1;
        int hMinX = int.MaxValue, hMaxX = -1, hMinY = int.MaxValue, hMaxY = -1;
        long rgbErrorSum = 0, nonClearRgbErrorSum = 0;
        int matchCount = 0;
        Span<int> worstScore = stackalloc int[5];
        Span<int> worstIndex = stackalloc int[5];
        for (int k = 0; k < 5; k++) { worstScore[k] = -1; worstIndex[k] = -1; }
        for (int y = 0; y < Hw3DHeight; y++)
        {
            for (int x = 0; x < Hw3DWidth; x++)
            {
                int index = (y * Hw3DWidth) + x;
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
        int pixelCount = Hw3DWidth * Hw3DHeight;
        double rgbMAE = rgbErrorSum / (pixelCount * 3.0);
        double nonClearRgbMAE = nonClearUnion > 0 ? nonClearRgbErrorSum / (nonClearUnion * 3.0) : 0;
        double matchRate = matchCount * 100.0 / pixelCount;
        Log($"hw3dcheck: computePixels={computePixels} hw3dPixels={hwPixels} inter={intersection} union={union} nonClearIoU={iou:F2}% " +
            $"computeBBox=({cMinX},{cMaxX},{cMinY},{cMaxY}) hw3dBBox=({hMinX},{hMaxX},{hMinY},{hMaxY}) " +
            $"rgbMAE={rgbMAE:F2} nonClearRgbMAE={nonClearRgbMAE:F2} matchRate={matchRate:F2}%");
        if (nonClearRgbMAE > 3.0 || iou < 90.0)
        {
            for (int k = 0; k < 5; k++)
            {
                int index = worstIndex[k];
                if (index < 0) break;
                uint c = compute[index];
                uint h = hw[index];
                Log($"hw3dcheck-diff#{k + 1}: x={index % Hw3DWidth} y={index / Hw3DWidth} " +
                    $"compute=({c & 0x3F},{(c >> 8) & 0x3F},{(c >> 16) & 0x3F},{(c >> 24) & 0xFF}) " +
                    $"hw=({h & 0x3F},{(h >> 8) & 0x3F},{(h >> 16) & 0x3F},{(h >> 24) & 0xFF})");
            }
        }
    }
}

#define GLAD_VULKAN_IMPLEMENTATION
#define VMA_IMPLEMENTATION
#include "rml_vk_renderer.hpp"

#include "RmlUi_Vulkan/ShadersCompiledSPV.h"

#include <RmlUi/Core/Core.h>
#include <RmlUi/Core/FileInterface.h>
#include <RmlUi/Core/Log.h>
#include <SDL3/SDL_surface.h>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <limits>

namespace ui {
namespace {

VkDeviceSize align_up(VkDeviceSize v, VkDeviceSize align) {
    return (v + align - 1) & ~(align - 1);
}

VkShaderModule create_shader(VkDevice device, const uint8_t* code, size_t size) {
    VkShaderModuleCreateInfo info{};
    info.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO;
    info.codeSize = size;
    info.pCode = reinterpret_cast<const uint32_t*>(code);
    VkShaderModule mod = VK_NULL_HANDLE;
    if (vkCreateShaderModule(device, &info, nullptr, &mod) != VK_SUCCESS) {
        return VK_NULL_HANDLE;
    }
    return mod;
}

}  // namespace

RmlVkRenderer::~RmlVkRenderer() {
    Shutdown();
}

bool RmlVkRenderer::Init(VkInstance instance, VkPhysicalDevice physicalDevice, VkDevice device, VkQueue queue, uint32_t queueFamily) {
    if (mInitialized) {
        return true;
    }
    if (!instance || !physicalDevice || !device || !queue) {
        return false;
    }

    if (!gladLoaderLoadVulkan(instance, physicalDevice, device)) {
        Rml::Log::Message(Rml::Log::LT_ERROR, "ui/vk: gladLoaderLoadVulkan failed");
        return false;
    }

    mInstance = instance;
    mPhysicalDevice = physicalDevice;
    mDevice = device;
    mQueue = queue;
    mQueueFamily = queueFamily;

    VmaVulkanFunctions vmaFuncs{};
    vmaFuncs.vkGetInstanceProcAddr = vkGetInstanceProcAddr;
    vmaFuncs.vkGetDeviceProcAddr = vkGetDeviceProcAddr;

    VmaAllocatorCreateInfo allocInfo{};
    allocInfo.vulkanApiVersion = VK_API_VERSION_1_0;
    allocInfo.instance = mInstance;
    allocInfo.physicalDevice = mPhysicalDevice;
    allocInfo.device = mDevice;
    allocInfo.pVulkanFunctions = &vmaFuncs;
    if (vmaCreateAllocator(&allocInfo, &mAllocator) != VK_SUCCESS) {
        Rml::Log::Message(Rml::Log::LT_ERROR, "ui/vk: vmaCreateAllocator failed");
        return false;
    }

    VkPhysicalDeviceProperties props{};
    vkGetPhysicalDeviceProperties(mPhysicalDevice, &props);
    VkDeviceSize minAlign = std::max<VkDeviceSize>(props.limits.minUniformBufferOffsetAlignment, 16);
    mUboStride = align_up(sizeof(VertexPushUBO), minAlign);
    mUboCapacity = mUboStride * 4096;

    VkBufferCreateInfo uboInfo{};
    uboInfo.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO;
    uboInfo.size = mUboCapacity;
    uboInfo.usage = VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT;
    uboInfo.sharingMode = VK_SHARING_MODE_EXCLUSIVE;

    VmaAllocationCreateInfo uboAllocInfo{};
    uboAllocInfo.usage = VMA_MEMORY_USAGE_CPU_TO_GPU;
    uboAllocInfo.flags = VMA_ALLOCATION_CREATE_MAPPED_BIT;
    VmaAllocationInfo mappedInfo{};
    if (vmaCreateBuffer(mAllocator, &uboInfo, &uboAllocInfo, &mUboBuffer, &mUboAlloc, &mappedInfo) != VK_SUCCESS) {
        Rml::Log::Message(Rml::Log::LT_ERROR, "ui/vk: failed to create UBO ring buffer");
        Shutdown();
        return false;
    }
    mUboMapped = static_cast<uint8_t*>(mappedInfo.pMappedData);

    VkCommandPoolCreateInfo poolInfo{};
    poolInfo.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO;
    poolInfo.flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT | VK_COMMAND_POOL_CREATE_TRANSIENT_BIT;
    poolInfo.queueFamilyIndex = mQueueFamily;
    if (vkCreateCommandPool(mDevice, &poolInfo, nullptr, &mUploadPool) != VK_SUCCESS) {
        Shutdown();
        return false;
    }

    VkCommandBufferAllocateInfo cmdInfo{};
    cmdInfo.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO;
    cmdInfo.commandPool = mUploadPool;
    cmdInfo.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
    cmdInfo.commandBufferCount = 1;
    if (vkAllocateCommandBuffers(mDevice, &cmdInfo, &mUploadCmd) != VK_SUCCESS) {
        Shutdown();
        return false;
    }

    VkFenceCreateInfo fenceInfo{};
    fenceInfo.sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO;
    if (vkCreateFence(mDevice, &fenceInfo, nullptr, &mUploadFence) != VK_SUCCESS) {
        Shutdown();
        return false;
    }

    mVertShader = create_shader(mDevice, shader_vert, sizeof(shader_vert));
    mFragColorShader = create_shader(mDevice, shader_frag_color, sizeof(shader_frag_color));
    mFragTexShader = create_shader(mDevice, shader_frag_texture, sizeof(shader_frag_texture));
    if (!mVertShader || !mFragColorShader || !mFragTexShader) {
        Shutdown();
        return false;
    }

    // set 0 binding 1: dynamic UBO
    {
        VkDescriptorSetLayoutBinding b{};
        b.binding = 1;
        b.descriptorType = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC;
        b.descriptorCount = 1;
        b.stageFlags = VK_SHADER_STAGE_VERTEX_BIT;

        VkDescriptorSetLayoutCreateInfo info{};
        info.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO;
        info.bindingCount = 1;
        info.pBindings = &b;
        if (vkCreateDescriptorSetLayout(mDevice, &info, nullptr, &mUboLayout) != VK_SUCCESS) {
            Shutdown();
            return false;
        }
    }
    // set 1 binding 2: combined image sampler
    {
        VkDescriptorSetLayoutBinding b{};
        b.binding = 2;
        b.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
        b.descriptorCount = 1;
        b.stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT;

        VkDescriptorSetLayoutCreateInfo info{};
        info.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO;
        info.bindingCount = 1;
        info.pBindings = &b;
        if (vkCreateDescriptorSetLayout(mDevice, &info, nullptr, &mTexLayout) != VK_SUCCESS) {
            Shutdown();
            return false;
        }
    }

    VkDescriptorSetLayout layouts[] = {mUboLayout, mTexLayout};
    VkPipelineLayoutCreateInfo plInfo{};
    plInfo.sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO;
    plInfo.setLayoutCount = 2;
    plInfo.pSetLayouts = layouts;
    if (vkCreatePipelineLayout(mDevice, &plInfo, nullptr, &mPipelineLayout) != VK_SUCCESS) {
        Shutdown();
        return false;
    }

    VkSamplerCreateInfo sampInfo{};
    sampInfo.sType = VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO;
    sampInfo.magFilter = VK_FILTER_LINEAR;
    sampInfo.minFilter = VK_FILTER_LINEAR;
    sampInfo.addressModeU = VK_SAMPLER_ADDRESS_MODE_REPEAT;
    sampInfo.addressModeV = VK_SAMPLER_ADDRESS_MODE_REPEAT;
    sampInfo.addressModeW = VK_SAMPLER_ADDRESS_MODE_REPEAT;
    if (vkCreateSampler(mDevice, &sampInfo, nullptr, &mSampler) != VK_SUCCESS) {
        Shutdown();
        return false;
    }

    VkDescriptorPoolSize poolSizes[] = {
        {VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC, 8},
        {VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 512},
    };
    VkDescriptorPoolCreateInfo dpInfo{};
    dpInfo.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO;
    dpInfo.flags = VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT;
    dpInfo.maxSets = 520;
    dpInfo.poolSizeCount = 2;
    dpInfo.pPoolSizes = poolSizes;
    if (vkCreateDescriptorPool(mDevice, &dpInfo, nullptr, &mDescriptorPool) != VK_SUCCESS) {
        Shutdown();
        return false;
    }

    VkDescriptorSetAllocateInfo dsAlloc{};
    dsAlloc.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO;
    dsAlloc.descriptorPool = mDescriptorPool;
    dsAlloc.descriptorSetCount = 1;
    dsAlloc.pSetLayouts = &mUboLayout;
    if (vkAllocateDescriptorSets(mDevice, &dsAlloc, &mUboSet) != VK_SUCCESS) {
        Shutdown();
        return false;
    }

    VkDescriptorBufferInfo dbInfo{};
    dbInfo.buffer = mUboBuffer;
    dbInfo.offset = 0;
    dbInfo.range = sizeof(VertexPushUBO);

    VkWriteDescriptorSet write{};
    write.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
    write.dstSet = mUboSet;
    write.dstBinding = 1;
    write.descriptorCount = 1;
    write.descriptorType = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC;
    write.pBufferInfo = &dbInfo;
    vkUpdateDescriptorSets(mDevice, 1, &write, 0, nullptr);

    mInitialized = true;
    FlushPendingTextures();
    return true;
}

void RmlVkRenderer::Shutdown() {
    if (!mDevice) {
        return;
    }
    vkDeviceWaitIdle(mDevice);
    ClearOverlay();
    FlushGarbage();
    FlushGarbage();
    DestroyRenderPassAndPipelines();

    if (mDescriptorPool) {
        vkDestroyDescriptorPool(mDevice, mDescriptorPool, nullptr);
        mDescriptorPool = VK_NULL_HANDLE;
    }
    mUboSet = VK_NULL_HANDLE;
    if (mSampler) {
        vkDestroySampler(mDevice, mSampler, nullptr);
        mSampler = VK_NULL_HANDLE;
    }
    if (mPipelineLayout) {
        vkDestroyPipelineLayout(mDevice, mPipelineLayout, nullptr);
        mPipelineLayout = VK_NULL_HANDLE;
    }
    if (mUboLayout) {
        vkDestroyDescriptorSetLayout(mDevice, mUboLayout, nullptr);
        mUboLayout = VK_NULL_HANDLE;
    }
    if (mTexLayout) {
        vkDestroyDescriptorSetLayout(mDevice, mTexLayout, nullptr);
        mTexLayout = VK_NULL_HANDLE;
    }
    if (mVertShader) {
        vkDestroyShaderModule(mDevice, mVertShader, nullptr);
        mVertShader = VK_NULL_HANDLE;
    }
    if (mFragColorShader) {
        vkDestroyShaderModule(mDevice, mFragColorShader, nullptr);
        mFragColorShader = VK_NULL_HANDLE;
    }
    if (mFragTexShader) {
        vkDestroyShaderModule(mDevice, mFragTexShader, nullptr);
        mFragTexShader = VK_NULL_HANDLE;
    }
    WaitPendingUpload();
    if (mUploadFence) {
        vkDestroyFence(mDevice, mUploadFence, nullptr);
        mUploadFence = VK_NULL_HANDLE;
    }
    if (mUploadPool) {
        vkDestroyCommandPool(mDevice, mUploadPool, nullptr);
        mUploadPool = VK_NULL_HANDLE;
    }
    if (mUboBuffer) {
        vmaDestroyBuffer(mAllocator, mUboBuffer, mUboAlloc);
        mUboBuffer = VK_NULL_HANDLE;
        mUboAlloc = VK_NULL_HANDLE;
        mUboMapped = nullptr;
    }
    if (mAllocator) {
        vmaDestroyAllocator(mAllocator);
        mAllocator = VK_NULL_HANDLE;
    }
    mDevice = VK_NULL_HANDLE;
    mInitialized = false;
    for (Texture* t : mPendingTextures) {
        delete t;
    }
    mPendingTextures.clear();
}

void RmlVkRenderer::DestroyRenderPassAndPipelines() {
    for (auto& [k, fb] : mFramebuffers) {
        vkDestroyFramebuffer(mDevice, fb, nullptr);
    }
    mFramebuffers.clear();

    if (mPipeColor) {
        vkDestroyPipeline(mDevice, mPipeColor, nullptr);
        mPipeColor = VK_NULL_HANDLE;
    }
    if (mPipeTexture) {
        vkDestroyPipeline(mDevice, mPipeTexture, nullptr);
        mPipeTexture = VK_NULL_HANDLE;
    }
    if (mRenderPass) {
        vkDestroyRenderPass(mDevice, mRenderPass, nullptr);
        mRenderPass = VK_NULL_HANDLE;
    }
    mTargetFormat = VK_FORMAT_UNDEFINED;
}

bool RmlVkRenderer::EnsureRenderPassAndPipelines(VkFormat format) {
    if (mTargetFormat == format && mRenderPass && mPipeColor && mPipeTexture) {
        return true;
    }
    vkDeviceWaitIdle(mDevice);
    DestroyRenderPassAndPipelines();

    VkAttachmentDescription colorAtt{};
    colorAtt.format = format;
    colorAtt.samples = VK_SAMPLE_COUNT_1_BIT;
    colorAtt.loadOp = VK_ATTACHMENT_LOAD_OP_LOAD;
    colorAtt.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
    colorAtt.stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
    colorAtt.stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE;
    colorAtt.initialLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
    colorAtt.finalLayout = VK_IMAGE_LAYOUT_PRESENT_SRC_KHR;

    VkAttachmentReference colorRef{};
    colorRef.attachment = 0;
    colorRef.layout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;

    VkSubpassDescription subpass{};
    subpass.pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS;
    subpass.colorAttachmentCount = 1;
    subpass.pColorAttachments = &colorRef;

    VkSubpassDependency dep{};
    dep.srcSubpass = VK_SUBPASS_EXTERNAL;
    dep.dstSubpass = 0;
    dep.srcStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
    dep.dstStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
    dep.srcAccessMask = 0;
    dep.dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;

    VkRenderPassCreateInfo rpInfo{};
    rpInfo.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO;
    rpInfo.attachmentCount = 1;
    rpInfo.pAttachments = &colorAtt;
    rpInfo.subpassCount = 1;
    rpInfo.pSubpasses = &subpass;
    rpInfo.dependencyCount = 1;
    rpInfo.pDependencies = &dep;
    if (vkCreateRenderPass(mDevice, &rpInfo, nullptr, &mRenderPass) != VK_SUCCESS) {
        return false;
    }

    VkVertexInputBindingDescription binding{};
    binding.binding = 0;
    binding.stride = sizeof(Rml::Vertex);
    binding.inputRate = VK_VERTEX_INPUT_RATE_VERTEX;

    VkVertexInputAttributeDescription attrs[3]{};
    attrs[0] = {0, 0, VK_FORMAT_R32G32_SFLOAT, static_cast<uint32_t>(offsetof(Rml::Vertex, position))};
    attrs[1] = {1, 0, VK_FORMAT_R8G8B8A8_UNORM, static_cast<uint32_t>(offsetof(Rml::Vertex, colour))};
    attrs[2] = {2, 0, VK_FORMAT_R32G32_SFLOAT, static_cast<uint32_t>(offsetof(Rml::Vertex, tex_coord))};

    VkPipelineVertexInputStateCreateInfo vertexInput{};
    vertexInput.sType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO;
    vertexInput.vertexBindingDescriptionCount = 1;
    vertexInput.pVertexBindingDescriptions = &binding;
    vertexInput.vertexAttributeDescriptionCount = 3;
    vertexInput.pVertexAttributeDescriptions = attrs;

    VkPipelineInputAssemblyStateCreateInfo ia{};
    ia.sType = VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO;
    ia.topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;

    VkPipelineViewportStateCreateInfo vp{};
    vp.sType = VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO;
    vp.viewportCount = 1;
    vp.scissorCount = 1;

    VkPipelineRasterizationStateCreateInfo rs{};
    rs.sType = VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO;
    rs.polygonMode = VK_POLYGON_MODE_FILL;
    rs.cullMode = VK_CULL_MODE_NONE;
    rs.frontFace = VK_FRONT_FACE_COUNTER_CLOCKWISE;
    rs.lineWidth = 1.0f;

    VkPipelineMultisampleStateCreateInfo ms{};
    ms.sType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO;
    ms.rasterizationSamples = VK_SAMPLE_COUNT_1_BIT;

    VkPipelineDepthStencilStateCreateInfo ds{};
    ds.sType = VK_STRUCTURE_TYPE_PIPELINE_DEPTH_STENCIL_STATE_CREATE_INFO;

    VkPipelineColorBlendAttachmentState blendAtt{};
    blendAtt.colorWriteMask = VK_COLOR_COMPONENT_R_BIT | VK_COLOR_COMPONENT_G_BIT | VK_COLOR_COMPONENT_B_BIT | VK_COLOR_COMPONENT_A_BIT;
    blendAtt.blendEnable = VK_TRUE;
    blendAtt.srcColorBlendFactor = VK_BLEND_FACTOR_ONE;
    blendAtt.dstColorBlendFactor = VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA;
    blendAtt.colorBlendOp = VK_BLEND_OP_ADD;
    blendAtt.srcAlphaBlendFactor = VK_BLEND_FACTOR_ONE;
    blendAtt.dstAlphaBlendFactor = VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA;
    blendAtt.alphaBlendOp = VK_BLEND_OP_ADD;

    VkPipelineColorBlendStateCreateInfo cb{};
    cb.sType = VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO;
    cb.attachmentCount = 1;
    cb.pAttachments = &blendAtt;

    VkDynamicState dynStates[] = {VK_DYNAMIC_STATE_VIEWPORT, VK_DYNAMIC_STATE_SCISSOR};
    VkPipelineDynamicStateCreateInfo dyn{};
    dyn.sType = VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO;
    dyn.dynamicStateCount = 2;
    dyn.pDynamicStates = dynStates;

    VkPipelineShaderStageCreateInfo stages[2]{};
    stages[0].sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
    stages[0].stage = VK_SHADER_STAGE_VERTEX_BIT;
    stages[0].module = mVertShader;
    stages[0].pName = "main";

    stages[1].sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
    stages[1].stage = VK_SHADER_STAGE_FRAGMENT_BIT;
    stages[1].module = mFragColorShader;
    stages[1].pName = "main";

    VkGraphicsPipelineCreateInfo gp{};
    gp.sType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO;
    gp.stageCount = 2;
    gp.pStages = stages;
    gp.pVertexInputState = &vertexInput;
    gp.pInputAssemblyState = &ia;
    gp.pViewportState = &vp;
    gp.pRasterizationState = &rs;
    gp.pMultisampleState = &ms;
    gp.pDepthStencilState = &ds;
    gp.pColorBlendState = &cb;
    gp.pDynamicState = &dyn;
    gp.layout = mPipelineLayout;
    gp.renderPass = mRenderPass;
    gp.subpass = 0;

    if (vkCreateGraphicsPipelines(mDevice, VK_NULL_HANDLE, 1, &gp, nullptr, &mPipeColor) != VK_SUCCESS) {
        DestroyRenderPassAndPipelines();
        return false;
    }

    stages[1].module = mFragTexShader;
    if (vkCreateGraphicsPipelines(mDevice, VK_NULL_HANDLE, 1, &gp, nullptr, &mPipeTexture) != VK_SUCCESS) {
        DestroyRenderPassAndPipelines();
        return false;
    }

    mTargetFormat = format;
    return true;
}

VkFramebuffer RmlVkRenderer::GetOrCreateFramebuffer(VkImageView view, uint32_t width, uint32_t height) {
    FramebufferKey key{reinterpret_cast<uint64_t>(view), width, height};
    if (auto it = mFramebuffers.find(key); it != mFramebuffers.end()) {
        return it->second;
    }
    VkFramebufferCreateInfo info{};
    info.sType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO;
    info.renderPass = mRenderPass;
    info.attachmentCount = 1;
    info.pAttachments = &view;
    info.width = width;
    info.height = height;
    info.layers = 1;
    VkFramebuffer fb = VK_NULL_HANDLE;
    if (vkCreateFramebuffer(mDevice, &info, nullptr, &fb) == VK_SUCCESS) {
        mFramebuffers.emplace(key, fb);
    }
    return fb;
}

void RmlVkRenderer::FlushGarbage() {
    for (Geometry* g : mPrevGarbageGeometry) {
        if (g->vertexBuffer) vmaDestroyBuffer(mAllocator, g->vertexBuffer, g->vertexAlloc);
        if (g->indexBuffer) vmaDestroyBuffer(mAllocator, g->indexBuffer, g->indexAlloc);
        delete g;
    }
    mPrevGarbageGeometry.clear();
    mPrevGarbageGeometry.swap(mGarbageGeometry);

    for (Texture* t : mPrevGarbageTextures) {
        if (t->pending) {
            auto it = std::find(mPendingTextures.begin(), mPendingTextures.end(), t);
            if (it != mPendingTextures.end()) {
                mPendingTextures.erase(it);
            }
            delete t;
            continue;
        }
        if (t->set && mDescriptorPool) vkFreeDescriptorSets(mDevice, mDescriptorPool, 1, &t->set);
        if (t->view) vkDestroyImageView(mDevice, t->view, nullptr);
        if (t->image) vmaDestroyImage(mAllocator, t->image, t->alloc);
        delete t;
    }
    mPrevGarbageTextures.clear();
    mPrevGarbageTextures.swap(mGarbageTextures);
}

bool RmlVkRenderer::BeginFrame(VkCommandBuffer cmd, VkImage targetImage, VkImageView targetView, VkFormat format,
                               uint32_t width, uint32_t height, VkImageLayout currentLayout) {
    if (!mInitialized || !cmd || !targetImage || !targetView || width == 0 || height == 0) {
        return false;
    }

    FlushGarbage();
    if (!EnsureRenderPassAndPipelines(format)) {
        return false;
    }

    VkFramebuffer fb = GetOrCreateFramebuffer(targetView, width, height);
    if (!fb) {
        return false;
    }

    mCmd = cmd;
    mWidth = width;
    mHeight = height;
    mUboFrameIndex ^= 1u;
    VkDeviceSize halfCap = mUboCapacity / 2;
    mUboOffset = mUboFrameIndex * halfCap;
    mUboFrameLimit = mUboOffset + halfCap;
    mScissorEnabled = false;
    mScissorRegion = {};
    mClipMaskEnabled = false;
    mClipMaskRect = {};
    mHasClipMaskRect = false;
    mLayerStack.clear();
    mLayerStack.push_back(0);
    mNextLayer = 1;

    Rml::Matrix4f ortho = Rml::Matrix4f::ProjectOrtho(0.0f, float(width), float(height), 0.0f, -10000.0f, 10000.0f);
    Rml::Matrix4f corr;
    corr.SetColumns(
        Rml::Vector4f(1.0f, 0.0f, 0.0f, 0.0f),
        Rml::Vector4f(0.0f, -1.0f, 0.0f, 0.0f),
        Rml::Vector4f(0.0f, 0.0f, 0.5f, 0.0f),
        Rml::Vector4f(0.0f, 0.0f, 0.5f, 1.0f));
    mProjection = corr * ortho;
    mTransform = mProjection;

    VkImageMemoryBarrier barrier{};
    barrier.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
    barrier.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    barrier.dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
    barrier.oldLayout = currentLayout;
    barrier.newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
    barrier.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    barrier.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    barrier.image = targetImage;
    barrier.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    vkCmdPipelineBarrier(mCmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                         0, 0, nullptr, 0, nullptr, 1, &barrier);

    VkRenderPassBeginInfo rpBegin{};
    rpBegin.sType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO;
    rpBegin.renderPass = mRenderPass;
    rpBegin.framebuffer = fb;
    rpBegin.renderArea = {{0, 0}, {width, height}};
    vkCmdBeginRenderPass(mCmd, &rpBegin, VK_SUBPASS_CONTENTS_INLINE);
    mInRenderPass = true;

    VkViewport vp{0.0f, 0.0f, float(width), float(height), 0.0f, 1.0f};
    vkCmdSetViewport(mCmd, 0, 1, &vp);
    VkRect2D full{{0, 0}, {width, height}};
    vkCmdSetScissor(mCmd, 0, 1, &full);
    return true;
}

void RmlVkRenderer::EndFrame() {
    if (mInRenderPass && mCmd) {
        vkCmdEndRenderPass(mCmd);
    }
    mInRenderPass = false;
    mCmd = VK_NULL_HANDLE;
}

void RmlVkRenderer::InvalidateFramebuffers() {
    if (!mDevice) return;
    for (auto& [k, fb] : mFramebuffers) {
        vkDestroyFramebuffer(mDevice, fb, nullptr);
    }
    mFramebuffers.clear();
}

void RmlVkRenderer::WaitPendingUpload() {
    if (!mUploadInFlight) return;
    vkWaitForFences(mDevice, 1, &mUploadFence, VK_TRUE, UINT64_MAX);
    if (mPendingStaging) {
        vmaDestroyBuffer(mAllocator, mPendingStaging, mPendingStagingAlloc);
        mPendingStaging = VK_NULL_HANDLE;
        mPendingStagingAlloc = VK_NULL_HANDLE;
    }
    mUploadInFlight = false;
}

bool RmlVkRenderer::SetOverlay(int slot, const Rml::byte* rgba, int width, int height,
                               uint32_t x0, uint32_t y0, uint32_t x1, uint32_t y1) {
    if (slot < 0 || slot >= 3 || !mInitialized || !rgba || width <= 0 || height <= 0 ||
        x1 <= x0 || y1 <= y0) {
        return false;
    }
    OverlaySlot& s = mOverlays[slot];
    const size_t bytes = size_t(width) * size_t(height) * 4;

    // 纹理复用：尺寸相同则只更新已有 VkImage 内容，不重建 image/view/descriptor set。
    if (!s.texture || s.width != width || s.height != height) {
        if (s.texture) { ReleaseTexture(s.texture); s.texture = 0; }
        s.texture = GenerateTexture({rgba, bytes}, {width, height});
        if (!s.texture) return false;
        s.width = width;
        s.height = height;
    } else {
        auto* t = reinterpret_cast<Texture*>(s.texture);
        VkBuffer staging = VK_NULL_HANDLE;
        VmaAllocation stagingAlloc = VK_NULL_HANDLE;
        VkBufferCreateInfo bInfo{};
        bInfo.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO;
        bInfo.size = bytes;
        bInfo.usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT;
        VmaAllocationCreateInfo aInfo{};
        aInfo.usage = VMA_MEMORY_USAGE_CPU_TO_GPU;
        aInfo.flags = VMA_ALLOCATION_CREATE_MAPPED_BIT;
        VmaAllocationInfo mInfo{};
        if (vmaCreateBuffer(mAllocator, &bInfo, &aInfo, &staging, &stagingAlloc, &mInfo) != VK_SUCCESS) {
            return false;
        }
        std::memcpy(mInfo.pMappedData, rgba, bytes);
        WaitPendingUpload(); // 等上一次异步上传完成，才能复用上传命令缓冲/fence

        vkResetFences(mDevice, 1, &mUploadFence);
        vkResetCommandPool(mDevice, mUploadPool, 0);
        VkCommandBufferBeginInfo beginInfo{};
        beginInfo.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO;
        beginInfo.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
        vkBeginCommandBuffer(mUploadCmd, &beginInfo);

        VkImageMemoryBarrier toDst{};
        toDst.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
        toDst.srcAccessMask = VK_ACCESS_SHADER_READ_BIT;
        toDst.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
        toDst.oldLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
        toDst.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
        toDst.image = t->image;
        toDst.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        vkCmdPipelineBarrier(mUploadCmd, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT,
                             0, 0, nullptr, 0, nullptr, 1, &toDst);

        VkBufferImageCopy region{};
        region.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
        region.imageExtent = {uint32_t(width), uint32_t(height), 1};
        vkCmdCopyBufferToImage(mUploadCmd, staging, t->image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &region);

        VkImageMemoryBarrier toSample{};
        toSample.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
        toSample.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
        toSample.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
        toSample.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
        toSample.newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
        toSample.image = t->image;
        toSample.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        vkCmdPipelineBarrier(mUploadCmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                             0, 0, nullptr, 0, nullptr, 1, &toSample);

        vkEndCommandBuffer(mUploadCmd);
        VkSubmitInfo submitInfo{};
        submitInfo.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO;
        submitInfo.commandBufferCount = 1;
        submitInfo.pCommandBuffers = &mUploadCmd;
        vkQueueSubmit(mQueue, 1, &submitInfo, mUploadFence);
        // 异步：不在渲染线程同步等 GPU，暂存缓冲与等待延后到下一次上传/清理（同队列保证绘制顺序）。
        mPendingStaging = staging;
        mPendingStagingAlloc = stagingAlloc;
        mUploadInFlight = true;
    }

    // quad 复用：仅当目标矩形变化时重新编译。
    if (!s.quad || s.x0 != x0 || s.y0 != y0 || s.x1 != x1 || s.y1 != y1) {
        if (s.quad) { ReleaseGeometry(s.quad); s.quad = 0; }
        const float fx0 = float(x0), fy0 = float(y0);
        const float fx1 = float(x1), fy1 = float(y1);
        const Rml::ColourbPremultiplied white(255, 255, 255, 255);
        Rml::Vertex vertices[4] = {
            {Rml::Vector2f{fx0, fy0}, white, Rml::Vector2f{0.0f, 0.0f}},
            {Rml::Vector2f{fx1, fy0}, white, Rml::Vector2f{1.0f, 0.0f}},
            {Rml::Vector2f{fx1, fy1}, white, Rml::Vector2f{1.0f, 1.0f}},
            {Rml::Vector2f{fx0, fy1}, white, Rml::Vector2f{0.0f, 1.0f}},
        };
        const int indices[6] = {0, 1, 2, 0, 2, 3};
        s.quad = CompileGeometry({vertices, 4}, {indices, 6});
        if (!s.quad) return false;
        s.x0 = x0; s.y0 = y0; s.x1 = x1; s.y1 = y1;
    }
    s.active = true;
    return true;
}

void RmlVkRenderer::SetOverlayOffset(int slot, float offsetX, float offsetY) {
    if (slot < 0 || slot >= 3) return;
    mOverlays[slot].offsetX = offsetX;
    mOverlays[slot].offsetY = offsetY;
}

void RmlVkRenderer::ClearOverlay(int slot) {
    if (slot < 0 || slot >= 3) return;
    WaitPendingUpload(); // 可能在拷贝该槽纹理，先等完成再释放
    OverlaySlot& s = mOverlays[slot];
    if (s.texture) { ReleaseTexture(s.texture); s.texture = 0; }
    if (s.quad) { ReleaseGeometry(s.quad); s.quad = 0; }
    s.active = false;
    s.width = s.height = 0;
    s.offsetX = s.offsetY = 0.0f;
}

void RmlVkRenderer::ClearOverlay() {
    ClearOverlay(0);
    ClearOverlay(1);
    ClearOverlay(2);
}

void RmlVkRenderer::RenderOverlay() {
    if (!mInRenderPass || !mCmd) return;
    for (int slot = 0; slot < 3; ++slot) {
        OverlaySlot& s = mOverlays[slot];
        if (!s.active || !s.quad || !s.texture) continue;
        auto* g = reinterpret_cast<Geometry*>(s.quad);
        auto* t = reinterpret_cast<Texture*>(s.texture);
        if (!t->set || mUboOffset + mUboStride > mUboCapacity) continue;

        auto* ubo = reinterpret_cast<VertexPushUBO*>(mUboMapped + mUboOffset);
        ubo->transform = mProjection;
        ubo->translate = Rml::Vector2f{s.offsetX, s.offsetY};
        uint32_t dynOffset = static_cast<uint32_t>(mUboOffset);
        mUboOffset += mUboStride;

        // 偏移量用于光标悬浮动画：扩大裁剪框避免平移时被裁掉。
        int32_t margin = static_cast<int32_t>(std::ceil(std::max(std::fabs(s.offsetX), std::fabs(s.offsetY)))) + 1;
        int32_t sx0 = static_cast<int32_t>(s.x0) - margin;
        int32_t sy0 = static_cast<int32_t>(s.y0) - margin;
        int32_t sx1 = static_cast<int32_t>(s.x1) + margin;
        int32_t sy1 = static_cast<int32_t>(s.y1) + margin;
        if (sx0 < 0) sx0 = 0;
        if (sy0 < 0) sy0 = 0;
        if (sx1 > static_cast<int32_t>(mWidth)) sx1 = static_cast<int32_t>(mWidth);
        if (sy1 > static_cast<int32_t>(mHeight)) sy1 = static_cast<int32_t>(mHeight);
        VkRect2D scissor{
            {sx0, sy0},
            {static_cast<uint32_t>(sx1 - sx0), static_cast<uint32_t>(sy1 - sy0)}};
        vkCmdSetScissor(mCmd, 0, 1, &scissor);

        vkCmdBindPipeline(mCmd, VK_PIPELINE_BIND_POINT_GRAPHICS, mPipeTexture);
        VkDescriptorSet sets[] = {mUboSet, t->set};
        vkCmdBindDescriptorSets(mCmd, VK_PIPELINE_BIND_POINT_GRAPHICS, mPipelineLayout, 0, 2, sets, 1, &dynOffset);

        VkDeviceSize vbOffset = 0;
        vkCmdBindVertexBuffers(mCmd, 0, 1, &g->vertexBuffer, &vbOffset);
        vkCmdBindIndexBuffer(mCmd, g->indexBuffer, 0, VK_INDEX_TYPE_UINT32);
        vkCmdDrawIndexed(mCmd, g->indexCount, 1, 0, 0, 0);
    }
    VkRect2D full{{0, 0}, {mWidth, mHeight}};
    vkCmdSetScissor(mCmd, 0, 1, &full);
}

Rml::CompiledGeometryHandle RmlVkRenderer::CompileGeometry(Rml::Span<const Rml::Vertex> vertices, Rml::Span<const int> indices) {
    if (!mInitialized || vertices.empty() || indices.empty()) {
        return 0;
    }

    auto* g = new Geometry{};
    g->indexCount = static_cast<uint32_t>(indices.size());

    // Record the local-space AABB so a clip mask can be approximated by a hardware scissor later.
    g->minX = g->maxX = vertices[0].position.x;
    g->minY = g->maxY = vertices[0].position.y;
    for (const Rml::Vertex& v : vertices) {
        g->minX = std::min(g->minX, v.position.x);
        g->minY = std::min(g->minY, v.position.y);
        g->maxX = std::max(g->maxX, v.position.x);
        g->maxY = std::max(g->maxY, v.position.y);
    }
    g->hasBounds = true;

    auto createHostBuffer = [&](VkDeviceSize size, VkBufferUsageFlags usage, const void* src, VkBuffer& outBuf, VmaAllocation& outAlloc) {
        VkBufferCreateInfo bInfo{};
        bInfo.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO;
        bInfo.size = size;
        bInfo.usage = usage;
        bInfo.sharingMode = VK_SHARING_MODE_EXCLUSIVE;

        VmaAllocationCreateInfo aInfo{};
        aInfo.usage = VMA_MEMORY_USAGE_CPU_TO_GPU;
        aInfo.flags = VMA_ALLOCATION_CREATE_MAPPED_BIT;
        VmaAllocationInfo mInfo{};
        if (vmaCreateBuffer(mAllocator, &bInfo, &aInfo, &outBuf, &outAlloc, &mInfo) != VK_SUCCESS) {
            return false;
        }
        std::memcpy(mInfo.pMappedData, src, static_cast<size_t>(size));
        return true;
    };

    if (!createHostBuffer(vertices.size() * sizeof(Rml::Vertex), VK_BUFFER_USAGE_VERTEX_BUFFER_BIT, vertices.data(), g->vertexBuffer, g->vertexAlloc) ||
        !createHostBuffer(indices.size() * sizeof(int), VK_BUFFER_USAGE_INDEX_BUFFER_BIT, indices.data(), g->indexBuffer, g->indexAlloc)) {
        mGarbageGeometry.push_back(g);
        return 0;
    }
    return reinterpret_cast<Rml::CompiledGeometryHandle>(g);
}

void RmlVkRenderer::RenderGeometry(Rml::CompiledGeometryHandle handle, Rml::Vector2f translation, Rml::TextureHandle texture) {
    if (!mInRenderPass || !mCmd || !handle) {
        return;
    }
    if (!mLayerStack.empty() && mLayerStack.back() != 0) {
        return;
    }
    if (mUboOffset + mUboStride > mUboFrameLimit) {
        return;
    }

    auto* g = reinterpret_cast<Geometry*>(handle);
    auto* t = reinterpret_cast<Texture*>(texture);

    auto* ubo = reinterpret_cast<VertexPushUBO*>(mUboMapped + mUboOffset);
    ubo->transform = mTransform;
    ubo->translate = translation;
    uint32_t dynOffset = static_cast<uint32_t>(mUboOffset);
    mUboOffset += mUboStride;

    const bool hasTex = (t && t->set);
    vkCmdBindPipeline(mCmd, VK_PIPELINE_BIND_POINT_GRAPHICS, hasTex ? mPipeTexture : mPipeColor);
    if (hasTex) {
        VkDescriptorSet sets[] = {mUboSet, t->set};
        vkCmdBindDescriptorSets(mCmd, VK_PIPELINE_BIND_POINT_GRAPHICS, mPipelineLayout, 0, 2, sets, 1, &dynOffset);
    } else {
        vkCmdBindDescriptorSets(mCmd, VK_PIPELINE_BIND_POINT_GRAPHICS, mPipelineLayout, 0, 1, &mUboSet, 1, &dynOffset);
    }

    VkDeviceSize vbOffset = 0;
    vkCmdBindVertexBuffers(mCmd, 0, 1, &g->vertexBuffer, &vbOffset);
    vkCmdBindIndexBuffer(mCmd, g->indexBuffer, 0, VK_INDEX_TYPE_UINT32);
    vkCmdDrawIndexed(mCmd, g->indexCount, 1, 0, 0, 0);
}

void RmlVkRenderer::ReleaseGeometry(Rml::CompiledGeometryHandle handle) {
    if (handle) {
        mGarbageGeometry.push_back(reinterpret_cast<Geometry*>(handle));
    }
}

Rml::TextureHandle RmlVkRenderer::LoadTexture(Rml::Vector2i& texture_dimensions, const Rml::String& source) {
    const bool isPrompt = source.find("prompts/") != Rml::String::npos;
    Rml::FileInterface* fi = Rml::GetFileInterface();
    if (!fi) {
        if (isPrompt) std::fprintf(stderr, "[PROMPTS] LoadTexture FAIL no FileInterface: %s\n", source.c_str());
        return 0;
    }
    Rml::FileHandle fh = fi->Open(source);
    if (!fh) {
        if (isPrompt) std::fprintf(stderr, "[PROMPTS] LoadTexture FAIL Open: %s\n", source.c_str());
        return 0;
    }
    fi->Seek(fh, 0, SEEK_END);
    size_t len = fi->Tell(fh);
    fi->Seek(fh, 0, SEEK_SET);
    std::vector<uint8_t> data(len);
    if (len > 0) {
        fi->Read(data.data(), len, fh);
    }
    fi->Close(fh);

    SDL_IOStream* io = SDL_IOFromConstMem(data.data(), data.size());
    SDL_Surface* png = io ? SDL_LoadPNG_IO(io, true) : nullptr;
    if (!png) {
        if (isPrompt) std::fprintf(stderr, "[PROMPTS] LoadTexture FAIL SDL_LoadPNG_IO(%zu bytes): %s (%s)\n", data.size(), source.c_str(), SDL_GetError());
        return 0;
    }
    SDL_Surface* rgba = SDL_ConvertSurface(png, SDL_PIXELFORMAT_RGBA32);
    SDL_DestroySurface(png);
    if (!rgba) {
        return 0;
    }
    const bool isDirectionalPrompt = isPrompt &&
        (source.find("dpad_") != Rml::String::npos ||
         source.find("kb_vertical") != Rml::String::npos ||
         source.find("kb_horizontal") != Rml::String::npos);
    std::vector<Rml::byte> pixels(size_t(rgba->w) * size_t(rgba->h) * 4);
    for (int y = 0; y < rgba->h; ++y) {
        const auto* src = static_cast<const uint8_t*>(rgba->pixels) + size_t(y) * size_t(rgba->pitch);
        auto* dst = pixels.data() + size_t(y) * size_t(rgba->w) * 4;
        for (int x = 0; x < rgba->w; ++x) {
            uint32_t r = src[x * 4 + 0];
            uint32_t g = src[x * 4 + 1];
            uint32_t b = src[x * 4 + 2];
            const uint32_t a = src[x * 4 + 3];
            if (isPrompt && a > 0) {
                const uint32_t maxC = std::max({r, g, b});
                const uint32_t minC = std::min({r, g, b});
                const bool isColored = (maxC - minC > 18);
                if (isDirectionalPrompt) {
                    // 方向键图标原本用彩色高亮当前方向（如上下）；去色时高亮方向保持纯白，非高亮方向压暗为深灰，避免看反。
                    if (isColored) {
                        r = g = b = 250;
                    } else if (minC > 180) {
                        r = g = b = 105;
                    }
                } else if (isColored) {
                    // 将彩色手柄提示图标去色为柔和中性灰白，保留与纯白底之间的对比度。
                    const float lum = 0.299f * float(r) + 0.587f * float(g) + 0.114f * float(b);
                    const uint32_t gray = static_cast<uint32_t>(std::clamp(lum * 0.65f + 85.0f, 0.0f, 230.0f));
                    r = g = b = gray;
                }
            }
            dst[x * 4 + 0] = static_cast<uint8_t>((r * a) / 255);
            dst[x * 4 + 1] = static_cast<uint8_t>((g * a) / 255);
            dst[x * 4 + 2] = static_cast<uint8_t>((b * a) / 255);
            dst[x * 4 + 3] = static_cast<uint8_t>(a);
        }
    }
    texture_dimensions = {rgba->w, rgba->h};
    SDL_DestroySurface(rgba);
    Rml::TextureHandle tex = GenerateTexture({pixels.data(), pixels.size()}, texture_dimensions);
    return tex;
}

bool RmlVkRenderer::UploadTexture(Texture* t, const Rml::byte* data, size_t size, uint32_t w, uint32_t h) {
    if (!mInitialized || !t || !data || size == 0 || w == 0 || h == 0) {
        return false;
    }
    WaitPendingUpload(); // 会复用同一个上传池/命令缓冲/fence

    VkBuffer staging = VK_NULL_HANDLE;
    VmaAllocation stagingAlloc = VK_NULL_HANDLE;
    {
        VkBufferCreateInfo bInfo{};
        bInfo.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO;
        bInfo.size = size;
        bInfo.usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT;
        bInfo.sharingMode = VK_SHARING_MODE_EXCLUSIVE;

        VmaAllocationCreateInfo aInfo{};
        aInfo.usage = VMA_MEMORY_USAGE_CPU_TO_GPU;
        aInfo.flags = VMA_ALLOCATION_CREATE_MAPPED_BIT;
        VmaAllocationInfo mInfo{};
        if (vmaCreateBuffer(mAllocator, &bInfo, &aInfo, &staging, &stagingAlloc, &mInfo) != VK_SUCCESS) {
            return false;
        }
        std::memcpy(mInfo.pMappedData, data, size);
    }

    VkImageCreateInfo imgInfo{};
    imgInfo.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO;
    imgInfo.imageType = VK_IMAGE_TYPE_2D;
    imgInfo.format = VK_FORMAT_R8G8B8A8_UNORM;
    imgInfo.extent = {w, h, 1};
    imgInfo.mipLevels = 1;
    imgInfo.arrayLayers = 1;
    imgInfo.samples = VK_SAMPLE_COUNT_1_BIT;
    imgInfo.tiling = VK_IMAGE_TILING_OPTIMAL;
    imgInfo.usage = VK_IMAGE_USAGE_TRANSFER_DST_BIT | VK_IMAGE_USAGE_SAMPLED_BIT;
    imgInfo.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    imgInfo.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;

    VmaAllocationCreateInfo imgAllocInfo{};
    imgAllocInfo.usage = VMA_MEMORY_USAGE_GPU_ONLY;
    if (vmaCreateImage(mAllocator, &imgInfo, &imgAllocInfo, &t->image, &t->alloc, nullptr) != VK_SUCCESS) {
        vmaDestroyBuffer(mAllocator, staging, stagingAlloc);
        return false;
    }

    vkResetFences(mDevice, 1, &mUploadFence);
    vkResetCommandPool(mDevice, mUploadPool, 0);

    VkCommandBufferBeginInfo beginInfo{};
    beginInfo.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO;
    beginInfo.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
    vkBeginCommandBuffer(mUploadCmd, &beginInfo);

    VkImageMemoryBarrier toDst{};
    toDst.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
    toDst.srcAccessMask = 0;
    toDst.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    toDst.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    toDst.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    toDst.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    toDst.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    toDst.image = t->image;
    toDst.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    vkCmdPipelineBarrier(mUploadCmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT,
                         0, 0, nullptr, 0, nullptr, 1, &toDst);

    VkBufferImageCopy region{};
    region.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
    region.imageExtent = {w, h, 1};
    vkCmdCopyBufferToImage(mUploadCmd, staging, t->image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &region);

    VkImageMemoryBarrier toSample{};
    toSample.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
    toSample.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    toSample.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
    toSample.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    toSample.newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
    toSample.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    toSample.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    toSample.image = t->image;
    toSample.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    vkCmdPipelineBarrier(mUploadCmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
                         0, 0, nullptr, 0, nullptr, 1, &toSample);

    vkEndCommandBuffer(mUploadCmd);

    VkSubmitInfo submitInfo{};
    submitInfo.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO;
    submitInfo.commandBufferCount = 1;
    submitInfo.pCommandBuffers = &mUploadCmd;
    vkQueueSubmit(mQueue, 1, &submitInfo, mUploadFence);
    vkWaitForFences(mDevice, 1, &mUploadFence, VK_TRUE, UINT64_MAX);
    vmaDestroyBuffer(mAllocator, staging, stagingAlloc);

    VkImageViewCreateInfo ivInfo{};
    ivInfo.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO;
    ivInfo.image = t->image;
    ivInfo.viewType = VK_IMAGE_VIEW_TYPE_2D;
    ivInfo.format = VK_FORMAT_R8G8B8A8_UNORM;
    ivInfo.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    if (vkCreateImageView(mDevice, &ivInfo, nullptr, &t->view) != VK_SUCCESS) {
        return false;
    }

    VkDescriptorSetAllocateInfo dsAlloc{};
    dsAlloc.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO;
    dsAlloc.descriptorPool = mDescriptorPool;
    dsAlloc.descriptorSetCount = 1;
    dsAlloc.pSetLayouts = &mTexLayout;
    if (vkAllocateDescriptorSets(mDevice, &dsAlloc, &t->set) != VK_SUCCESS) {
        return false;
    }

    VkDescriptorImageInfo imgDesc{};
    imgDesc.sampler = mSampler;
    imgDesc.imageView = t->view;
    imgDesc.imageLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

    VkWriteDescriptorSet write{};
    write.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
    write.dstSet = t->set;
    write.dstBinding = 2;
    write.descriptorCount = 1;
    write.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
    write.pImageInfo = &imgDesc;
    vkUpdateDescriptorSets(mDevice, 1, &write, 0, nullptr);
    return true;
}

void RmlVkRenderer::FlushPendingTextures() {
    if (!mInitialized || mPendingTextures.empty()) {
        return;
    }
    auto pending = std::move(mPendingTextures);
    mPendingTextures.clear();
    for (Texture* t : pending) {
        if (!t) continue;
        UploadTexture(t, t->pendingPixels.data(), t->pendingPixels.size(), t->pendingWidth, t->pendingHeight);
        t->pendingPixels.clear();
        t->pendingPixels.shrink_to_fit();
        t->pendingWidth = 0;
        t->pendingHeight = 0;
        t->pending = false;
    }
}

Rml::TextureHandle RmlVkRenderer::GenerateTexture(Rml::Span<const Rml::byte> source, Rml::Vector2i source_dimensions) {
    if (source.empty() || source_dimensions.x <= 0 || source_dimensions.y <= 0) {
        return 0;
    }
    auto* t = new Texture{};
    const uint32_t w = static_cast<uint32_t>(source_dimensions.x);
    const uint32_t h = static_cast<uint32_t>(source_dimensions.y);

    if (!mInitialized) {
        // Vulkan 尚未就绪时暂存像素并返回有效句柄，避免 RmlUi 将失败结果 handle=0 永久缓存为白框。
        t->pendingPixels.assign(source.data(), source.data() + source.size());
        t->pendingWidth = w;
        t->pendingHeight = h;
        t->pending = true;
        mPendingTextures.push_back(t);
        return reinterpret_cast<Rml::TextureHandle>(t);
    }

    if (!UploadTexture(t, source.data(), source.size(), w, h)) {
        mGarbageTextures.push_back(t);
        return 0;
    }
    return reinterpret_cast<Rml::TextureHandle>(t);
}

void RmlVkRenderer::ReleaseTexture(Rml::TextureHandle texture) {
    if (texture) {
        mGarbageTextures.push_back(reinterpret_cast<Texture*>(texture));
    }
}

void RmlVkRenderer::ApplyActiveScissor() {
    if (!mInRenderPass || !mCmd) {
        return;
    }

    int32_t x = 0;
    int32_t y = 0;
    int32_t r = static_cast<int32_t>(mWidth);
    int32_t b = static_cast<int32_t>(mHeight);

    if (mScissorEnabled) {
        x = std::clamp(mScissorRegion.Left(), x, r);
        y = std::clamp(mScissorRegion.Top(), y, b);
        r = std::clamp(mScissorRegion.Right(), x, r);
        b = std::clamp(mScissorRegion.Bottom(), y, b);
    }

    if (mClipMaskEnabled && mHasClipMaskRect) {
        x = std::clamp(mClipMaskRect.Left(), x, r);
        y = std::clamp(mClipMaskRect.Top(), y, b);
        r = std::clamp(mClipMaskRect.Right(), x, r);
        b = std::clamp(mClipMaskRect.Bottom(), y, b);
    }

    VkRect2D rect{{x, y}, {static_cast<uint32_t>(r - x), static_cast<uint32_t>(b - y)}};
    vkCmdSetScissor(mCmd, 0, 1, &rect);
}

void RmlVkRenderer::EnableScissorRegion(bool enable) {
    mScissorEnabled = enable;
    ApplyActiveScissor();
}

void RmlVkRenderer::SetScissorRegion(Rml::Rectanglei region) {
    mScissorRegion = region;
    ApplyActiveScissor();
}

void RmlVkRenderer::SetTransform(const Rml::Matrix4f* transform) {
    mTransform = transform ? (mProjection * (*transform)) : mProjection;
}

void RmlVkRenderer::EnableClipMask(bool enable) {
    mClipMaskEnabled = enable;
    ApplyActiveScissor();
}

void RmlVkRenderer::RenderToClipMask(Rml::ClipMaskOperation operation, Rml::CompiledGeometryHandle geometry, Rml::Vector2f translation) {
    if (!geometry) {
        return;
    }
    const auto* g = reinterpret_cast<const Geometry*>(geometry);
    if (!g->hasBounds) {
        return;
    }

    // The vertex shader evaluates transform * vec4(position + translate, 0, 1); mirror that here so the mask
    // AABB lands in the same framebuffer pixel space as RenderGeometry. Content outside it is scissored away.
    const Rml::Vector2f local[4] = {
        {g->minX, g->minY},
        {g->maxX, g->minY},
        {g->minX, g->maxY},
        {g->maxX, g->maxY},
    };

    float minX = std::numeric_limits<float>::max();
    float minY = std::numeric_limits<float>::max();
    float maxX = std::numeric_limits<float>::lowest();
    float maxY = std::numeric_limits<float>::lowest();
    for (const Rml::Vector2f& p : local) {
        const Rml::Vector4f clip = mTransform * Rml::Vector4f(p.x + translation.x, p.y + translation.y, 0.0f, 1.0f);
        const float invW = clip.w != 0.0f ? 1.0f / clip.w : 1.0f;
        const float px = (clip.x * invW * 0.5f + 0.5f) * static_cast<float>(mWidth);
        const float py = (clip.y * invW * 0.5f + 0.5f) * static_cast<float>(mHeight);
        minX = std::min(minX, px);
        minY = std::min(minY, py);
        maxX = std::max(maxX, px);
        maxY = std::max(maxY, py);
    }

    const Rml::Rectanglei rect = Rml::Rectanglei::FromCorners(
        Rml::Vector2i(static_cast<int>(std::floor(minX)), static_cast<int>(std::floor(minY))),
        Rml::Vector2i(static_cast<int>(std::ceil(maxX)), static_cast<int>(std::ceil(maxY))));

    // SetInverse has no hardware-scissor equivalent; degrading it to Set keeps the mask conservative.
    if (operation == Rml::ClipMaskOperation::Intersect && mHasClipMaskRect) {
        mClipMaskRect = mClipMaskRect.Intersect(rect);
    } else {
        mClipMaskRect = rect;
    }
    mHasClipMaskRect = true;

    if (mClipMaskEnabled) {
        ApplyActiveScissor();
    }
}

Rml::LayerHandle RmlVkRenderer::PushLayer() {
    const Rml::LayerHandle h = mNextLayer++;
    mLayerStack.push_back(h);
    return h;
}

void RmlVkRenderer::PopLayer() {
    if (mLayerStack.size() > 1) {
        mLayerStack.pop_back();
    }
}

void RmlVkRenderer::CompositeLayers(Rml::LayerHandle, Rml::LayerHandle, Rml::BlendMode, Rml::Span<const Rml::CompiledFilterHandle>) {}

Rml::TextureHandle RmlVkRenderer::SaveLayerAsTexture() {
    return 0;
}

Rml::CompiledFilterHandle RmlVkRenderer::SaveLayerAsMaskImage() {
    return 0;
}

}  // namespace ui

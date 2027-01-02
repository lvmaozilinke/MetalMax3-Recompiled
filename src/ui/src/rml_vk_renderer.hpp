#pragma once

#include <RmlUi/Core/RenderInterface.h>

#if defined(_WIN32)
  #ifndef WIN32_LEAN_AND_MEAN
    #define WIN32_LEAN_AND_MEAN
  #endif
  #include <windows.h>
  #define VK_USE_PLATFORM_WIN32_KHR
#endif

#include "RmlUi_Include_Vulkan.h"

#include <cstdint>
#include <unordered_map>
#include <vector>

namespace ui {

class RmlVkRenderer final : public Rml::RenderInterface {
public:
    RmlVkRenderer() = default;
    ~RmlVkRenderer() override;

    bool Init(VkInstance instance, VkPhysicalDevice physicalDevice, VkDevice device, VkQueue queue, uint32_t queueFamily);
    void Shutdown();

    bool BeginFrame(VkCommandBuffer cmd, VkImage targetImage, VkImageView targetView, VkFormat format,
                    uint32_t width, uint32_t height, VkImageLayout currentLayout);
    void EndFrame();
    // Called right after the swapchain is recreated (GPU idle) so stale VkFramebuffer handles
    // bound to destroyed VkImageView pointers are never reused.
    void InvalidateFramebuffers();

    // 直接把一张 RGBA 位图贴到交换链矩形（通用 overlay，与 RmlUi 文档独立）。
    // 坐标为交换链像素；仅在内容变化时调用，静止帧不重复上传。
    bool SetOverlay(int slot, const Rml::byte* rgba, int width, int height,
                    uint32_t x0, uint32_t y0, uint32_t x1, uint32_t y1);
    void SetOverlayOffset(int slot, float offsetX, float offsetY);
    void ClearOverlay(int slot);
    void ClearOverlay();
    // 在 RmlUi context->Render() 之前调用（同一 render pass 内），让 RmlUi 窗口盖在 overlay 之上。
    void RenderOverlay();

    // Rml::RenderInterface
    Rml::CompiledGeometryHandle CompileGeometry(Rml::Span<const Rml::Vertex> vertices, Rml::Span<const int> indices) override;
    void RenderGeometry(Rml::CompiledGeometryHandle geometry, Rml::Vector2f translation, Rml::TextureHandle texture) override;
    void ReleaseGeometry(Rml::CompiledGeometryHandle geometry) override;

    Rml::TextureHandle LoadTexture(Rml::Vector2i& texture_dimensions, const Rml::String& source) override;
    Rml::TextureHandle GenerateTexture(Rml::Span<const Rml::byte> source, Rml::Vector2i source_dimensions) override;
    void ReleaseTexture(Rml::TextureHandle texture) override;

    void EnableScissorRegion(bool enable) override;
    void SetScissorRegion(Rml::Rectanglei region) override;
    void SetTransform(const Rml::Matrix4f* transform) override;
    void EnableClipMask(bool enable) override;
    void RenderToClipMask(Rml::ClipMaskOperation operation, Rml::CompiledGeometryHandle geometry, Rml::Vector2f translation) override;
    Rml::LayerHandle PushLayer() override;
    void PopLayer() override;
    void CompositeLayers(Rml::LayerHandle source, Rml::LayerHandle destination, Rml::BlendMode blend_mode, Rml::Span<const Rml::CompiledFilterHandle> filters) override;
    Rml::TextureHandle SaveLayerAsTexture() override;
    Rml::CompiledFilterHandle SaveLayerAsMaskImage() override;

private:
    struct VertexPushUBO {
        Rml::Matrix4f transform;
        Rml::Vector2f translate;
    };

    struct Geometry {
        VkBuffer vertexBuffer = VK_NULL_HANDLE;
        VmaAllocation vertexAlloc = VK_NULL_HANDLE;
        VkBuffer indexBuffer = VK_NULL_HANDLE;
        VmaAllocation indexAlloc = VK_NULL_HANDLE;
        uint32_t indexCount = 0;
        // Local-space (untranslated) axis-aligned bounds of the source vertices, used by RenderToClipMask.
        float minX = 0.0f;
        float minY = 0.0f;
        float maxX = 0.0f;
        float maxY = 0.0f;
        bool hasBounds = false;
    };

    struct Texture {
        VkImage image = VK_NULL_HANDLE;
        VmaAllocation alloc = VK_NULL_HANDLE;
        VkImageView view = VK_NULL_HANDLE;
        VkDescriptorSet set = VK_NULL_HANDLE;
        std::vector<Rml::byte> pendingPixels;
        uint32_t pendingWidth = 0;
        uint32_t pendingHeight = 0;
        bool pending = false;
    };

    struct FramebufferKey {
        uint64_t view;
        uint32_t width;
        uint32_t height;
        bool operator==(const FramebufferKey&) const = default;
    };

    struct FramebufferKeyHash {
        size_t operator()(const FramebufferKey& k) const noexcept {
            size_t h = std::hash<uint64_t>{}(k.view);
            h ^= std::hash<uint32_t>{}(k.width) + 0x9e3779b9 + (h << 6) + (h >> 2);
            h ^= std::hash<uint32_t>{}(k.height) + 0x9e3779b9 + (h << 6) + (h >> 2);
            return h;
        }
    };

    bool EnsureRenderPassAndPipelines(VkFormat format);
    void DestroyRenderPassAndPipelines();
    VkFramebuffer GetOrCreateFramebuffer(VkImageView view, uint32_t width, uint32_t height);
    bool UploadTexture(Texture* t, const Rml::byte* data, size_t size, uint32_t w, uint32_t h);
    void FlushPendingTextures();
    void FlushGarbage();
    // Recomputes and applies the effective scissor rectangle (viewport ∩ scissor region ∩ clip mask).
    void ApplyActiveScissor();

    VkInstance mInstance = VK_NULL_HANDLE;
    VkPhysicalDevice mPhysicalDevice = VK_NULL_HANDLE;
    VkDevice mDevice = VK_NULL_HANDLE;
    VkQueue mQueue = VK_NULL_HANDLE;
    uint32_t mQueueFamily = 0;
    VmaAllocator mAllocator = VK_NULL_HANDLE;

    VkCommandPool mUploadPool = VK_NULL_HANDLE;
    VkCommandBuffer mUploadCmd = VK_NULL_HANDLE;
    VkFence mUploadFence = VK_NULL_HANDLE;
    // 异步上传：提交后不立即等待 fence，等下一次复用上传资源/销毁纹理/关闭时再等待，
    // 避免 overlay 换页时在渲染线程上同步等 GPU 复制造成掉帧。
    VkBuffer mPendingStaging = VK_NULL_HANDLE;
    VmaAllocation mPendingStagingAlloc = VK_NULL_HANDLE;
    bool mUploadInFlight = false;
    void WaitPendingUpload();

    VkDescriptorSetLayout mUboLayout = VK_NULL_HANDLE;
    VkDescriptorSetLayout mTexLayout = VK_NULL_HANDLE;
    VkPipelineLayout mPipelineLayout = VK_NULL_HANDLE;
    VkDescriptorPool mDescriptorPool = VK_NULL_HANDLE;
    VkDescriptorSet mUboSet = VK_NULL_HANDLE;
    VkSampler mSampler = VK_NULL_HANDLE;

    VkShaderModule mVertShader = VK_NULL_HANDLE;
    VkShaderModule mFragColorShader = VK_NULL_HANDLE;
    VkShaderModule mFragTexShader = VK_NULL_HANDLE;

    VkFormat mTargetFormat = VK_FORMAT_UNDEFINED;
    VkRenderPass mRenderPass = VK_NULL_HANDLE;
    VkPipeline mPipeColor = VK_NULL_HANDLE;
    VkPipeline mPipeTexture = VK_NULL_HANDLE;

    VkBuffer mUboBuffer = VK_NULL_HANDLE;
    VmaAllocation mUboAlloc = VK_NULL_HANDLE;
    uint8_t* mUboMapped = nullptr;
    VkDeviceSize mUboCapacity = 0;
    VkDeviceSize mUboStride = 256;
    VkDeviceSize mUboOffset = 0;
    VkDeviceSize mUboFrameLimit = 0;
    uint32_t mUboFrameIndex = 0;

    std::unordered_map<FramebufferKey, VkFramebuffer, FramebufferKeyHash> mFramebuffers;
    std::vector<Geometry*> mGarbageGeometry;
    std::vector<Texture*> mGarbageTextures;
    std::vector<Geometry*> mPrevGarbageGeometry;
    std::vector<Texture*> mPrevGarbageTextures;
    std::vector<Texture*> mPendingTextures;

    VkCommandBuffer mCmd = VK_NULL_HANDLE;
    uint32_t mWidth = 0;
    uint32_t mHeight = 0;
    Rml::Matrix4f mProjection = Rml::Matrix4f::Identity();
    Rml::Matrix4f mTransform = Rml::Matrix4f::Identity();
    std::vector<Rml::LayerHandle> mLayerStack;
    Rml::LayerHandle mNextLayer = 1;
    bool mScissorEnabled = false;
    Rml::Rectanglei mScissorRegion{};
    bool mClipMaskEnabled = false;
    Rml::Rectanglei mClipMaskRect = {};
    bool mHasClipMaskRect = false;
    bool mInRenderPass = false;
    bool mInitialized = false;

    // 通用 RGBA overlay 槽（3 个）：由各功能包自定义用途（如列表/顶部面板/光标）。
    // 纹理与 quad 尽量复用，避免每帧重建导致掉帧。
    struct OverlaySlot {
        Rml::TextureHandle texture = 0;
        Rml::CompiledGeometryHandle quad = 0;
        bool active = false;
        uint32_t x0 = 0, y0 = 0, x1 = 0, y1 = 0;
        int width = 0, height = 0;
        float offsetX = 0.0f, offsetY = 0.0f;
    };
    OverlaySlot mOverlays[3];
};

}  // namespace ui

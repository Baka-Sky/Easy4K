// Easy4K FSR 3.1 离线视频超分（逐帧 PNG -> FSR3.1 Upscaler -> PNG）
// 依赖 AMD FidelityFX SDK 2.4 预编译库：
//   amd_fidelityfx_loader_dx12.dll / amd_fidelityfx_upscaler_dx12.dll
// 说明：FSR 3.1 是时域算法，需要运动矢量。当前版本 MV 置零且每帧 reset，
//       等价空域放大以避免拖影；后续可接入光流生成 MV。

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shlwapi.h>
#include <wincodec.h>
#include <d3d12.h>
#include <dxgi1_6.h>
#include <string>
#include <vector>
#include <filesystem>
#include <algorithm>
#include <cstdio>
#include <cstdarg>

#pragma comment(lib, "d3d12.lib")
#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "windowscodecs.lib")
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "shlwapi.lib")
#pragma comment(lib, "user32.lib")

#include "ffx_api.h"
#include "ffx_api_loader.h"
#include "ffx_api_dx12.h"
#include "ffx_upscale.h"
#include "ffx_framegeneration.h"
#include "ffx_api_framegeneration_dx12.h"

namespace fs = std::filesystem;

static void Fail(const char* msg, HRESULT hr = S_OK)
{
    if (FAILED(hr)) printf("[FSR3][ERROR] %s (hr=0x%08X)\n", msg, (unsigned)hr);
    else printf("[FSR3][ERROR] %s\n", msg);
    exit(1);
}

static void Log(const char* fmt, ...)
{
    va_list ap; va_start(ap, fmt);
    vprintf(fmt, ap);
    va_end(ap);
    printf("\n");
    fflush(stdout);
}

// ---------------- PNG IO (WIC) ----------------
struct Image { uint32_t w = 0, h = 0; std::vector<uint8_t> rgba; };

static IWICImagingFactory* g_wic = nullptr;

static void InitWic()
{
    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (FAILED(hr) && hr != RPC_E_CHANGED_MODE) Fail("CoInitializeEx", hr);
    hr = CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER,
                          IID_PPV_ARGS(&g_wic));
    if (FAILED(hr)) Fail("CoCreateInstance WIC", hr);
}

static bool LoadPng(const std::wstring& path, Image& img)
{
    IWICBitmapDecoder* dec = nullptr;
    if (FAILED(g_wic->CreateDecoderFromFilename(path.c_str(), nullptr, GENERIC_READ,
                                                WICDecodeMetadataCacheOnDemand, &dec)))
        return false;
    IWICBitmapFrameDecode* frame = nullptr;
    if (FAILED(dec->GetFrame(0, &frame))) { dec->Release(); return false; }
    IWICFormatConverter* conv = nullptr;
    if (FAILED(g_wic->CreateFormatConverter(&conv))) { frame->Release(); dec->Release(); return false; }
    HRESULT hr = conv->Initialize(frame, GUID_WICPixelFormat32bppRGBA,
                                  WICBitmapDitherTypeNone, nullptr, 0.0, WICBitmapPaletteTypeCustom);
    if (FAILED(hr)) { conv->Release(); frame->Release(); dec->Release(); return false; }
    UINT w = 0, h = 0;
    conv->GetSize(&w, &h);
    img.w = w; img.h = h;
    img.rgba.resize((size_t)w * h * 4);
    hr = conv->CopyPixels(nullptr, w * 4, (UINT)img.rgba.size(), img.rgba.data());
    conv->Release(); frame->Release(); dec->Release();
    return SUCCEEDED(hr);
}

static bool SavePng(const std::wstring& path, const Image& img)
{
    IStream* stream = nullptr;
    if (FAILED(SHCreateStreamOnFileEx(path.c_str(), STGM_CREATE | STGM_WRITE | STGM_SHARE_EXCLUSIVE,
                                      0, FALSE, nullptr, &stream)))
        return false;
    IWICBitmapEncoder* enc = nullptr;
    if (FAILED(g_wic->CreateEncoder(GUID_ContainerFormatPng, nullptr, &enc))) { stream->Release(); return false; }
    if (FAILED(enc->Initialize(stream, WICBitmapEncoderNoCache))) { enc->Release(); stream->Release(); return false; }
    IWICBitmapFrameEncode* frame = nullptr;
    IPropertyBag2* props = nullptr;
    if (FAILED(enc->CreateNewFrame(&frame, &props))) { enc->Release(); stream->Release(); return false; }
    frame->Initialize(props);
    frame->SetSize(img.w, img.h);
    WICPixelFormatGUID fmt = GUID_WICPixelFormat32bppRGBA;
    frame->SetPixelFormat(&fmt);
    // 编码器会把格式改成 BGRA/BGR，必须按其返回格式写；否则 R/B 互换造成整体偏色
    std::vector<uint8_t> conv;
    const BYTE* data = img.rgba.data();
    UINT stride = img.w * 4;
    if (IsEqualGUID(fmt, GUID_WICPixelFormat32bppBGRA))
    {
        conv.resize(img.rgba.size());
        for (size_t i = 0; i + 3 < img.rgba.size(); i += 4)
        {
            conv[i] = img.rgba[i + 2];
            conv[i + 1] = img.rgba[i + 1];
            conv[i + 2] = img.rgba[i];
            conv[i + 3] = img.rgba[i + 3];
        }
        data = conv.data();
    }
    else if (IsEqualGUID(fmt, GUID_WICPixelFormat32bppBGR))
    {
        stride = img.w * 3;
        conv.resize((size_t)img.w * img.h * 3);
        for (size_t i = 0, o = 0; i + 3 < img.rgba.size(); i += 4, o += 3)
        {
            conv[o] = img.rgba[i + 2];
            conv[o + 1] = img.rgba[i + 1];
            conv[o + 2] = img.rgba[i];
        }
        data = conv.data();
    }
    HRESULT hr = frame->WritePixels(img.h, stride, (UINT)(stride * img.h), (BYTE*)data);
    frame->Commit();
    enc->Commit();
    if (props) props->Release();
    frame->Release(); enc->Release(); stream->Release();
    return SUCCEEDED(hr);
}

// ---------------- DX12 ----------------
struct Gpu
{
    ID3D12Device* device = nullptr;
    ID3D12CommandQueue* queue = nullptr;
    ID3D12CommandAllocator* alloc = nullptr;
    ID3D12GraphicsCommandList* list = nullptr;
    ID3D12Fence* fence = nullptr;
    HANDLE fenceEvent = nullptr;
    UINT64 fenceValue = 0;
};

static void InitGpu(Gpu& g)
{
    IDXGIFactory1* factory = nullptr;
    if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory)))) Fail("CreateDXGIFactory1");
    IDXGIAdapter1* best = nullptr;
    SIZE_T bestVram = 0;
    for (UINT i = 0;; i++)
    {
        IDXGIAdapter1* adapter = nullptr;
        if (factory->EnumAdapters1(i, &adapter) == DXGI_ERROR_NOT_FOUND) break;
        DXGI_ADAPTER_DESC1 desc{};
        adapter->GetDesc1(&desc);
        if (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) { adapter->Release(); continue; }
        if (desc.DedicatedVideoMemory > bestVram) { if (best) best->Release(); best = adapter; bestVram = desc.DedicatedVideoMemory; }
        else adapter->Release();
    }
    factory->Release();
    if (!best) Fail("no DX12 GPU found");
    HRESULT hr = D3D12CreateDevice(best, D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&g.device));
    if (FAILED(hr)) Fail("D3D12CreateDevice", hr);
    { DXGI_ADAPTER_DESC1 d{}; best->GetDesc1(&d); Log("[FSR3] GPU: %ls", d.Description); }
    best->Release();

    D3D12_COMMAND_QUEUE_DESC qd{}; qd.Type = D3D12_COMMAND_LIST_TYPE_COMPUTE;
    if (FAILED(g.device->CreateCommandQueue(&qd, IID_PPV_ARGS(&g.queue)))) Fail("CreateCommandQueue");
    if (FAILED(g.device->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_COMPUTE, IID_PPV_ARGS(&g.alloc)))) Fail("CreateCommandAllocator");
    if (FAILED(g.device->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_COMPUTE, g.alloc, nullptr,
                                           IID_PPV_ARGS(&g.list)))) Fail("CreateCommandList");
    g.list->Close();
    if (FAILED(g.device->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&g.fence)))) Fail("CreateFence");
    g.fenceEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
}

static void WaitGpu(Gpu& g)
{
    g.fenceValue++;
    g.queue->Signal(g.fence, g.fenceValue);
    if (g.fence->GetCompletedValue() < g.fenceValue)
    {
        g.fence->SetEventOnCompletion(g.fenceValue, g.fenceEvent);
        WaitForSingleObject(g.fenceEvent, INFINITE);
    }
}

struct Tex
{
    ID3D12Resource* res = nullptr;
    D3D12_RESOURCE_STATES state = D3D12_RESOURCE_STATE_COMMON;
};

static Tex CreateTex(Gpu& g, UINT w, UINT h, DXGI_FORMAT fmt, bool uav)
{
    Tex t{};
    D3D12_RESOURCE_DESC d{};
    d.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
    d.Width = w; d.Height = h; d.DepthOrArraySize = 1; d.MipLevels = 1;
    d.Format = fmt; d.SampleDesc.Count = 1;
    d.Flags = uav ? D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS : D3D12_RESOURCE_FLAG_NONE;
    D3D12_HEAP_PROPERTIES hp{}; hp.Type = D3D12_HEAP_TYPE_DEFAULT;
    if (FAILED(g.device->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &d,
        D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&t.res)))) Fail("CreateCommittedResource(texture)");
    t.state = D3D12_RESOURCE_STATE_COMMON;
    return t;
}

static void Barrier(Gpu& g, ID3D12Resource* res, D3D12_RESOURCE_STATES from, D3D12_RESOURCE_STATES to)
{
    D3D12_RESOURCE_BARRIER b{};
    b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    b.Transition.pResource = res;
    b.Transition.StateBefore = from;
    b.Transition.StateAfter = to;
    b.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
    g.list->ResourceBarrier(1, &b);
}

static void Upload(Gpu& g, Tex& t, const void* pixels, UINT rowPitch)
{
    D3D12_RESOURCE_DESC d = t.res->GetDesc();
    D3D12_PLACED_SUBRESOURCE_FOOTPRINT fp{};
    UINT64 uploadSize = 0;
    g.device->GetCopyableFootprints(&d, 0, 1, 0, &fp, nullptr, nullptr, &uploadSize);
    D3D12_RESOURCE_DESC bd{};
    bd.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
    bd.Width = uploadSize; bd.Height = 1; bd.DepthOrArraySize = 1; bd.MipLevels = 1;
    bd.Format = DXGI_FORMAT_UNKNOWN; bd.SampleDesc.Count = 1;
    bd.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    D3D12_HEAP_PROPERTIES hp{}; hp.Type = D3D12_HEAP_TYPE_UPLOAD;
    ID3D12Resource* up = nullptr;
    if (FAILED(g.device->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &bd,
        D3D12_RESOURCE_STATE_GENERIC_READ, nullptr, IID_PPV_ARGS(&up)))) Fail("Create upload buffer");

    void* mapped = nullptr;
    up->Map(0, nullptr, &mapped);
    for (UINT y = 0; y < (UINT)d.Height; y++)
        memcpy((uint8_t*)mapped + fp.Offset + (size_t)y * fp.Footprint.RowPitch,
               (const uint8_t*)pixels + (size_t)y * rowPitch, rowPitch);
    up->Unmap(0, nullptr);

    g.alloc->Reset();
    g.list->Reset(g.alloc, nullptr);
    if (t.state != D3D12_RESOURCE_STATE_COPY_DEST) Barrier(g, t.res, t.state, D3D12_RESOURCE_STATE_COPY_DEST);
    D3D12_TEXTURE_COPY_LOCATION dst{}; dst.pResource = t.res; dst.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
    D3D12_TEXTURE_COPY_LOCATION src{}; src.pResource = up; src.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT; src.PlacedFootprint = fp;
    g.list->CopyTextureRegion(&dst, 0, 0, 0, &src, nullptr);
    g.list->Close();
    ID3D12CommandList* lists[] = { g.list };
    g.queue->ExecuteCommandLists(1, lists);
    WaitGpu(g);
    up->Release();
    t.state = D3D12_RESOURCE_STATE_COPY_DEST;
}

static Image Readback(Gpu& g, Tex& t, UINT w, UINT h)
{
    Image img; img.w = w; img.h = h;
    UINT rowPitch = w * 4;
    UINT64 size = (UINT64)rowPitch * h;
    D3D12_RESOURCE_DESC bd{};
    bd.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
    bd.Width = size; bd.Height = 1; bd.DepthOrArraySize = 1; bd.MipLevels = 1;
    bd.Format = DXGI_FORMAT_UNKNOWN; bd.SampleDesc.Count = 1; bd.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    D3D12_HEAP_PROPERTIES hp{}; hp.Type = D3D12_HEAP_TYPE_READBACK;
    ID3D12Resource* rb = nullptr;
    if (FAILED(g.device->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &bd,
        D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&rb)))) Fail("Create readback buffer");

    g.alloc->Reset(); g.list->Reset(g.alloc, nullptr);
    if (t.state != D3D12_RESOURCE_STATE_COPY_SOURCE) Barrier(g, t.res, t.state, D3D12_RESOURCE_STATE_COPY_SOURCE);
    D3D12_TEXTURE_COPY_LOCATION dst{}; dst.pResource = rb; dst.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
    dst.PlacedFootprint.Footprint.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    dst.PlacedFootprint.Footprint.Width = w; dst.PlacedFootprint.Footprint.Height = h;
    dst.PlacedFootprint.Footprint.Depth = 1; dst.PlacedFootprint.Footprint.RowPitch = rowPitch;
    D3D12_TEXTURE_COPY_LOCATION src{}; src.pResource = t.res; src.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
    g.list->CopyTextureRegion(&dst, 0, 0, 0, &src, nullptr);
    g.list->Close();
    ID3D12CommandList* lists[] = { g.list };
    g.queue->ExecuteCommandLists(1, lists);
    WaitGpu(g);

    void* mapped = nullptr; rb->Map(0, nullptr, &mapped);
    img.rgba.assign((uint8_t*)mapped, (uint8_t*)mapped + size);
    rb->Unmap(0, nullptr);
    rb->Release();
    t.state = D3D12_RESOURCE_STATE_COPY_SOURCE;
    return img;
}

// ---------------- FSR 3.1 帧生成（离线 2x，经代理交换链 Present 触发） ----------------
struct FgCapture
{
    Gpu* g = nullptr;
    ffxFunctions* fn = nullptr;
    ffxContext fg = nullptr;
    UINT w = 0, h = 0;
    std::vector<Tex> frames;
};

static ffxReturnCode_t FgGenCb(ffxDispatchDescFrameGeneration* p, void* u)
{
    auto* s = reinterpret_cast<FgCapture*>(u);
    ffxReturnCode_t rc = s->fn->Dispatch(&s->fg, &p->header);
    if (rc != FFX_API_RETURN_OK) return rc;
    if (!p->outputs[0].resource || !p->commandList) return FFX_API_RETURN_OK;
    auto* cl = reinterpret_cast<ID3D12GraphicsCommandList*>(p->commandList);
    auto* src = reinterpret_cast<ID3D12Resource*>(p->outputs[0].resource);
    Tex t = CreateTex(*s->g, s->w, s->h, DXGI_FORMAT_R8G8B8A8_UNORM, false);
    D3D12_RESOURCE_BARRIER b{};
    b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    b.Transition.pResource = src;
    b.Transition.StateBefore = D3D12_RESOURCE_STATE_COMMON;
    b.Transition.StateAfter = D3D12_RESOURCE_STATE_COPY_SOURCE;
    b.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
    cl->ResourceBarrier(1, &b);
    cl->CopyResource(t.res, src);
    b.Transition.StateBefore = D3D12_RESOURCE_STATE_COPY_SOURCE;
    b.Transition.StateAfter = D3D12_RESOURCE_STATE_COMMON;
    cl->ResourceBarrier(1, &b);
    t.state = D3D12_RESOURCE_STATE_COPY_DEST;
    s->frames.push_back(t);
    return FFX_API_RETURN_OK;
}

static HWND MakeHiddenWindow(UINT w, UINT h)
{
    WNDCLASSW wc{};
    wc.lpfnWndProc = DefWindowProcW;
    wc.hInstance = GetModuleHandleW(nullptr);
    wc.lpszClassName = L"Easy4KFsr3Fg";
    RegisterClassW(&wc);
    // 放到屏幕外且不激活：交换链仍可 Present，但用户看不到窗口
    HWND win = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, wc.lpszClassName, L"", WS_POPUP,
                               -32000, -32000, (int)w, (int)h,
                               nullptr, nullptr, wc.hInstance, nullptr);
    ShowWindow(win, SW_SHOWNOACTIVATE);
    return win;
}

static int RunFrameGeneration(Gpu& g, ffxFunctions& fn, const std::vector<fs::path>& files,
                              const fs::path& outDir, int multiplier)
{
    if (multiplier != 2)
    {
        printf("[FSR3][ERROR] frame generation supports 2x only (requested %dx)\n", multiplier);
        return 1;
    }

    Image first;
    if (!LoadPng(files[0].wstring(), first)) Fail("failed to load first frame");
    UINT w = first.w, h = first.h;
    Log("[FSR3] frame-gen %ux%u, frames=%zu, 2x", w, h, files.size());

    HWND hwnd = MakeHiddenWindow(w, h);
    if (!hwnd) Fail("CreateWindowEx failed");

    IDXGIFactory2* factory = nullptr;
    if (FAILED(CreateDXGIFactory2(0, IID_PPV_ARGS(&factory)))) Fail("CreateDXGIFactory2");

    ID3D12CommandQueue* presentQueue = nullptr;
    D3D12_COMMAND_QUEUE_DESC pqd{}; pqd.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
    if (FAILED(g.device->CreateCommandQueue(&pqd, IID_PPV_ARGS(&presentQueue)))) Fail("Create present queue");
    ID3D12CommandAllocator* dalloc = nullptr;
    ID3D12GraphicsCommandList* dlist = nullptr;
    g.device->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&dalloc));
    g.device->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, dalloc, nullptr, IID_PPV_ARGS(&dlist));
    dlist->Close();
    ID3D12Fence* pFence = nullptr;
    HANDLE pEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    g.device->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&pFence));
    UINT64 pFenceValue = 0;
    auto waitPresent = [&]() {
        pFenceValue++; presentQueue->Signal(pFence, pFenceValue);
        if (pFence->GetCompletedValue() < pFenceValue) { pFence->SetEventOnCompletion(pFenceValue, pEvent); WaitForSingleObject(pEvent, INFINITE); }
    };

    DXGI_SWAP_CHAIN_DESC1 scd{};
    scd.Width = w; scd.Height = h;
    scd.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    scd.SampleDesc.Count = 1;
    scd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    scd.BufferCount = 3;
    scd.Scaling = DXGI_SCALING_STRETCH;
    scd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
    scd.AlphaMode = DXGI_ALPHA_MODE_IGNORE;

    ffxCreateBackendDX12Desc backend{};
    backend.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_BACKEND_DX12;
    backend.device = g.device;

    IDXGISwapChain4* swap = nullptr;
    ffxCreateContextDescFrameGenerationSwapChainForHwndDX12 sc{};
    sc.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_FRAMEGENERATIONSWAPCHAIN_FOR_HWND_DX12;
    sc.swapchain = &swap; sc.hwnd = hwnd; sc.desc = &scd; sc.gameQueue = presentQueue; sc.dxgiFactory = factory;
    ffxCreateContextDescFrameGenerationSwapChainVersionDX12 scv{};
    scv.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_FRAMEGENERATIONSWAPCHAIN_VERSION_DX12;
    scv.version = FFX_FRAMEGENERATION_SWAPCHAIN_DX12_VERSION;
    sc.header.pNext = &scv.header; scv.header.pNext = &backend.header;

    ffxContext swapCtx = nullptr;
    ffxReturnCode_t rc = fn.CreateContext(&swapCtx, &sc.header, nullptr);
    if (rc != FFX_API_RETURN_OK || !swap) { printf("[FSR3][ERROR] create swapchain context=%u\n", rc); return 1; }
    Log("[FSR3] swapchain context ok");

    ffxCreateContextDescFrameGeneration fg{};
    fg.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_FRAMEGENERATION;
    fg.displaySize = { w, h }; fg.maxRenderSize = { w, h };
    fg.backBufferFormat = FFX_API_SURFACE_FORMAT_R8G8B8A8_UNORM;
    ffxCreateContextDescFrameGenerationVersion fgv{};
    fgv.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_FRAMEGENERATION_VERSION;
    fgv.version = FFX_FRAMEGENERATION_VERSION;
    fg.header.pNext = &fgv.header; fgv.header.pNext = &backend.header;
    ffxContext fgCtx = nullptr;
    rc = fn.CreateContext(&fgCtx, &fg.header, nullptr);
    if (rc != FFX_API_RETURN_OK) { printf("[FSR3][ERROR] create frame-gen context=%u\n", rc); return 1; }
    Log("[FSR3] fg context ok");

    Tex color = CreateTex(g, w, h, DXGI_FORMAT_R8G8B8A8_UNORM, false);
    Tex depth = CreateTex(g, w, h, DXGI_FORMAT_R32_FLOAT, false);
    Tex mvTex = CreateTex(g, w, h, DXGI_FORMAT_R16G16_FLOAT, false);
    std::vector<float> depthData((size_t)w * h, 1.0f);
    std::vector<uint16_t> mvData((size_t)w * h * 2, 0);
    Upload(g, depth, depthData.data(), w * 4);
    Upload(g, mvTex, mvData.data(), w * 4);
    Log("[FSR3] textures ready");

    FgCapture cap{};
    cap.g = &g; cap.fn = &fn; cap.fg = fgCtx; cap.w = w; cap.h = h;

    int outIdx = 0;
    for (size_t i = 0; i < files.size(); i++)
    {
        Image img;
        if (!LoadPng(files[i].wstring(), img)) { Log("[FSR3][WARN] skip %ls", files[i].filename().c_str()); continue; }
        Upload(g, color, img.rgba.data(), w * 4);

        ffxConfigureDescFrameGeneration cfg{};
        cfg.header.type = FFX_API_CONFIGURE_DESC_TYPE_FRAMEGENERATION;
        cfg.swapChain = swap;
        cfg.frameGenerationCallback = FgGenCb;
        cfg.frameGenerationCallbackUserContext = &cap;
        cfg.frameGenerationEnabled = true;
        cfg.onlyPresentGenerated = false;
        cfg.generationRect = { 0, 0, (int32_t)w, (int32_t)h };
        cfg.frameID = (uint64_t)i;
        rc = fn.Configure(&fgCtx, &cfg.header);
        if (rc != FFX_API_RETURN_OK) { printf("[FSR3][ERROR] configure=%u (frame %zu)\n", rc, i); return 1; }

        // 把当前帧写进代理交换链的后台缓冲，FG 以它作为 presentColor
        UINT bi = swap->GetCurrentBackBufferIndex();
        ID3D12Resource* bb = nullptr;
        if (SUCCEEDED(swap->GetBuffer(bi, IID_PPV_ARGS(&bb))) && bb)
        {
            dalloc->Reset(); dlist->Reset(dalloc, nullptr);
            D3D12_RESOURCE_BARRIER b1{}; b1.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION; b1.Transition.pResource = bb;
            b1.Transition.StateBefore = D3D12_RESOURCE_STATE_PRESENT; b1.Transition.StateAfter = D3D12_RESOURCE_STATE_COPY_DEST;
            b1.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES; dlist->ResourceBarrier(1, &b1);
            dlist->CopyResource(bb, color.res);
            b1.Transition.StateBefore = D3D12_RESOURCE_STATE_COPY_DEST; b1.Transition.StateAfter = D3D12_RESOURCE_STATE_PRESENT;
            dlist->ResourceBarrier(1, &b1);
            dlist->Close();
            ID3D12CommandList* bl[] = { dlist };
            presentQueue->ExecuteCommandLists(1, bl);
            waitPresent();
            bb->Release();
        }

        dalloc->Reset(); dlist->Reset(dalloc, nullptr);
        ffxDispatchDescFrameGenerationPrepareV2 prep{};
        prep.header.type = FFX_API_DISPATCH_DESC_TYPE_FRAMEGENERATION_PREPARE_V2;
        prep.frameID = (uint64_t)i;
        prep.commandList = dlist;
        prep.renderSize = { w, h };
        prep.motionVectorScale = { 1.0f, 1.0f };
        prep.frameTimeDelta = 16.666f;
        prep.reset = (i == 0);
        prep.cameraNear = 0.1f; prep.cameraFar = 1000.0f; prep.cameraFovAngleVertical = 1.0f;
        prep.depth = ffxApiGetResourceDX12(depth.res, FFX_API_RESOURCE_STATE_COMPUTE_READ);
        prep.motionVectors = ffxApiGetResourceDX12(mvTex.res, FFX_API_RESOURCE_STATE_COMPUTE_READ);
        prep.cameraUp[1] = 1; prep.cameraRight[0] = 1; prep.cameraForward[2] = 1;
        rc = fn.Dispatch(&fgCtx, &prep.header);
        if (rc != FFX_API_RETURN_OK) { printf("[FSR3][ERROR] prepare=%u (frame %zu)\n", rc, i); return 1; }
        dlist->Close();
        ID3D12CommandList* pl[] = { dlist };
        presentQueue->ExecuteCommandLists(1, pl);
        waitPresent();

        size_t evStart = cap.frames.size();
        HRESULT hr = swap->Present(1, 0);
        if (FAILED(hr) && hr != DXGI_STATUS_OCCLUDED)
        {
            printf("[FSR3][ERROR] Present hr=0x%08X (frame %zu)\n", (unsigned)hr, i);
            return 1;
        }
        waitPresent();

        // 第 0 帧没有“前一张”，生成内容等于首帧，丢弃
        for (size_t k = evStart + (i == 0 ? 1 : 0); k < cap.frames.size(); k++)
        {
            Image interpImg = Readback(g, cap.frames[k], w, h);
            for (size_t a = 3; a < interpImg.rgba.size(); a += 4) interpImg.rgba[a] = 255;
            wchar_t name[64]; outIdx++;
            swprintf_s(name, L"%08d.png", outIdx);
            if (!SavePng((outDir / name).wstring(), interpImg)) Fail("save interp PNG failed");
        }
        // 立即释放本帧截取的纹理，否则长视频会按「帧数 × 1080p」累积显存
        for (auto& ft : cap.frames) if (ft.res) { ft.res->Release(); ft.res = nullptr; }
        cap.frames.clear();

        outIdx++;
        wchar_t name[64];
        swprintf_s(name, L"%08d.png", outIdx);
        if (!SavePng((outDir / name).wstring(), img)) Fail("save real PNG failed");

        if ((i + 1) % 5 == 0 || i + 1 == files.size())
            Log("[FSR3][progress] real=%zu/%zu out=%d", i + 1, files.size(), outIdx);
    }

    // 片尾补一张：2n-1 -> 2n，与流水线的补帧目标帧数对齐
    {
        Image tail;
        if (LoadPng(files.back().wstring(), tail))
        {
            outIdx++;
            wchar_t name[64]; swprintf_s(name, L"%08d.png", outIdx);
            SavePng((outDir / name).wstring(), tail);
        }
    }

    fn.DestroyContext(&fgCtx, nullptr);
    fn.DestroyContext(&swapCtx, nullptr);
    if (swap) swap->Release();
    factory->Release();
    dlist->Release(); dalloc->Release();
    presentQueue->Release();
    pFence->Release();
    CloseHandle(pEvent);
    DestroyWindow(hwnd);
    Log("[FSR3] frame-gen done, frames=%d", outIdx);
    return 0;
}

int wmain(int argc, wchar_t** argv)
{
    SetConsoleOutputCP(CP_UTF8);   // 中文日志按 UTF-8 输出，避免流水线日志乱码
    fs::path inDir, outDir;
    int scale = 2;
    int multiplier = 2;
    bool fg = false;
    bool roundtrip = false;
    float sharpness = 0.2f;
    for (int i = 1; i < argc; i++)
    {
        std::wstring a = argv[i];
        auto next = [&](fs::path& v) { if (i + 1 < argc) v = argv[++i]; };
        if (a == L"--input") next(inDir);
        else if (a == L"--output") next(outDir);
        else if (a == L"--scale") { if (i + 1 < argc) scale = _wtoi(argv[++i]); }
        else if (a == L"--sharpness") { if (i + 1 < argc) sharpness = (float)_wtof(argv[++i]); }
        else if (a == L"--fg") fg = true;
        else if (a == L"--roundtrip") roundtrip = true;
        else if (a == L"--multiplier") { if (i + 1 < argc) multiplier = _wtoi(argv[++i]); }
    }
    if (inDir.empty() || outDir.empty() || scale < 1) Fail("usage: --input <dir> --output <dir> --scale N [--sharpness 0..1]");
    if (!fs::exists(inDir)) Fail("input directory not found");
    fs::create_directories(outDir);

    std::vector<fs::path> files;
    for (auto& e : fs::directory_iterator(inDir))
        if (e.is_regular_file() && e.path().extension() == L".png") files.push_back(e.path());
    std::sort(files.begin(), files.end());
    if (files.empty()) Fail("no PNG frames in input directory");

    if (roundtrip)
    {
        InitWic();
        Image im;
        if (!LoadPng(files[0].wstring(), im)) Fail("load failed");
        if (!SavePng((outDir / L"00000001.png").wstring(), im)) Fail("save failed");
        return 0;
    }

    if (fg)
    {
        InitWic();
        wchar_t exeDir[MAX_PATH]{}; GetModuleFileNameW(nullptr, exeDir, MAX_PATH);
        fs::path dir = fs::path(exeDir).parent_path();
        SetDllDirectoryW(dir.wstring().c_str());
        HMODULE loader = LoadLibraryW(L"amd_fidelityfx_loader_dx12.dll");
        if (!loader) Fail("amd_fidelityfx_loader_dx12.dll not found");
        ffxFunctions fn{};
        ffxLoadFunctions(&fn, loader);
        if (!fn.CreateContext || !fn.Dispatch || !fn.Configure) Fail("FFX loader exports missing");
        Gpu g{}; InitGpu(g);
        // FSR3 Frame Generation 原生只有 2x；4x = 先跑一遍得到 2x 序列，再对 2x 序列跑一遍
        if (multiplier == 2)
            return RunFrameGeneration(g, fn, files, outDir, 2);
        if (multiplier == 4)
        {
            fs::path tmp = outDir; tmp += L"_2x_tmp";
            std::error_code ec;
            fs::remove_all(tmp, ec);
            fs::create_directories(tmp, ec);
            Log("[FSR3] 4x pass 1/2: %zu real frames -> 2x", files.size());
            int rc = RunFrameGeneration(g, fn, files, tmp, 2);
            if (rc != 0) { fs::remove_all(tmp, ec); return rc; }

            std::vector<fs::path> mid;
            for (auto& e : fs::directory_iterator(tmp))
                if (e.is_regular_file() && e.path().extension() == L".png") mid.push_back(e.path());
            std::sort(mid.begin(), mid.end());
            if (mid.empty()) { fs::remove_all(tmp, ec); Fail("4x pass 1 produced no frames"); }
            Log("[FSR3] 4x pass 2/2: %zu frames -> 4x", mid.size());

            rc = RunFrameGeneration(g, fn, mid, outDir, 2);
            fs::remove_all(tmp, ec);
            return rc;
        }
        printf("[FSR3][ERROR] frame generation supports 2x/4x only (requested %dx)\n", multiplier);
        return 1;
    }

    Image first;
    InitWic();
    if (!LoadPng(files[0].wstring(), first)) Fail("failed to load first frame");
    UINT rw = first.w, rh = first.h;
    UINT ow = rw * (UINT)scale, oh = rh * (UINT)scale;
    Log("[FSR3] input %ux%u -> output %ux%u, frames=%zu", rw, rh, ow, oh, files.size());

    wchar_t exeDir[MAX_PATH]{}; GetModuleFileNameW(nullptr, exeDir, MAX_PATH);
    fs::path dir = fs::path(exeDir).parent_path();
    SetDllDirectoryW(dir.wstring().c_str());
    HMODULE loader = LoadLibraryW(L"amd_fidelityfx_loader_dx12.dll");
    if (!loader) Fail("amd_fidelityfx_loader_dx12.dll not found");
    ffxFunctions fn{};
    ffxLoadFunctions(&fn, loader);
    if (!fn.CreateContext || !fn.Dispatch) Fail("FFX loader exports missing");

    Gpu g{}; InitGpu(g);

    Tex color = CreateTex(g, rw, rh, DXGI_FORMAT_R8G8B8A8_UNORM, false);
    Tex depth = CreateTex(g, rw, rh, DXGI_FORMAT_R32_FLOAT, false);
    Tex mv    = CreateTex(g, rw, rh, DXGI_FORMAT_R16G16_FLOAT, false);
    Tex out   = CreateTex(g, ow, oh, DXGI_FORMAT_R8G8B8A8_UNORM, true);

    std::vector<float> depthData((size_t)rw * rh, 1.0f);
    std::vector<uint16_t> mvData((size_t)rw * rh * 2, 0);
    Upload(g, depth, depthData.data(), rw * 4);
    Upload(g, mv, mvData.data(), rw * 4);

    ffxCreateBackendDX12Desc backend{};
    backend.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_BACKEND_DX12;
    backend.device = g.device;

    ffxCreateContextDescUpscale cc{};
    cc.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE;
    cc.header.pNext = &backend.header;
    cc.flags = FFX_UPSCALE_ENABLE_NON_LINEAR_COLORSPACE;
    cc.maxRenderSize = { rw, rh };
    cc.maxUpscaleSize = { ow, oh };
    cc.fpMessage = nullptr;

    ffxContext ctx = nullptr;
    ffxReturnCode_t rc = fn.CreateContext(&ctx, &cc.header, nullptr);
    if (rc != FFX_API_RETURN_OK) { printf("[FSR3][ERROR] ffxCreateContext=%u\n", rc); return 1; }

    int idx = 0;
    for (auto& f : files)
    {
        Image img;
        if (!LoadPng(f.wstring(), img)) { Log("[FSR3][WARN] skip %ls", f.filename().c_str()); continue; }
        if (img.w != rw || img.h != rh) Fail("frame size mismatch");
        Upload(g, color, img.rgba.data(), rw * 4);

        g.alloc->Reset();
        g.list->Reset(g.alloc, nullptr);

        ffxDispatchDescUpscale d{};
        d.header.type = FFX_API_DISPATCH_DESC_TYPE_UPSCALE;
        d.commandList = g.list;
        d.color = ffxApiGetResourceDX12(color.res, FFX_API_RESOURCE_STATE_COMPUTE_READ);
        d.depth = ffxApiGetResourceDX12(depth.res, FFX_API_RESOURCE_STATE_COMPUTE_READ);
        d.motionVectors = ffxApiGetResourceDX12(mv.res, FFX_API_RESOURCE_STATE_COMPUTE_READ);
        d.output = ffxApiGetResourceDX12(out.res, FFX_API_RESOURCE_STATE_UNORDERED_ACCESS);
        d.jitterOffset = { 0.0f, 0.0f };
        d.motionVectorScale = { 1.0f, 1.0f };
        d.renderSize = { rw, rh };
        d.upscaleSize = { ow, oh };
        d.enableSharpening = sharpness > 0.0f;
        d.sharpness = sharpness;
        d.frameTimeDelta = 16.666f;
        d.preExposure = 1.0f;
        d.reset = true;   // 零 MV：每帧重置，避免时域拖影
        d.cameraNear = 0.1f; d.cameraFar = 1000.0f; d.cameraFovAngleVertical = 1.0f;
        d.viewSpaceToMetersFactor = 0.0f;
        d.flags = 0;

        rc = fn.Dispatch(&ctx, &d.header);
        if (rc != FFX_API_RETURN_OK) { printf("[FSR3][ERROR] ffxDispatch=%u (frame %d)\n", rc, idx); return 1; }
        g.list->Close();
        ID3D12CommandList* lists[] = { g.list };
        g.queue->ExecuteCommandLists(1, lists);
        WaitGpu(g);

        Image outImg = Readback(g, out, ow, oh);
        // 输出沿用输入帧文件名（00000001.png 起），保证与拆帧编号一致
        if (!SavePng((outDir / f.filename()).wstring(), outImg)) Fail("failed to save PNG");

        idx++;
        if (idx % 10 == 0 || idx == (int)files.size())
            Log("[FSR3][progress] %d/%zu", idx, files.size());
    }

    fn.DestroyContext(&ctx, nullptr);
    Log("[FSR3] done, frames=%d", idx);
    return 0;
}

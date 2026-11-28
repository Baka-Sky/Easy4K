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

#include "ffx_api.h"
#include "ffx_api_loader.h"
#include "ffx_api_dx12.h"
#include "ffx_upscale.h"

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
    HRESULT hr = frame->WritePixels(img.h, img.w * 4, (UINT)img.rgba.size(), (BYTE*)img.rgba.data());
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

int wmain(int argc, wchar_t** argv)
{
    SetConsoleOutputCP(CP_UTF8);   // 中文日志按 UTF-8 输出，避免流水线日志乱码
    fs::path inDir, outDir;
    int scale = 2;
    float sharpness = 0.2f;
    for (int i = 1; i < argc; i++)
    {
        std::wstring a = argv[i];
        auto next = [&](fs::path& v) { if (i + 1 < argc) v = argv[++i]; };
        if (a == L"--input") next(inDir);
        else if (a == L"--output") next(outDir);
        else if (a == L"--scale") { if (i + 1 < argc) scale = _wtoi(argv[++i]); }
        else if (a == L"--sharpness") { if (i + 1 < argc) sharpness = (float)_wtof(argv[++i]); }
    }
    if (inDir.empty() || outDir.empty() || scale < 1) Fail("usage: --input <dir> --output <dir> --scale N [--sharpness 0..1]");
    if (!fs::exists(inDir)) Fail("input directory not found");
    fs::create_directories(outDir);

    std::vector<fs::path> files;
    for (auto& e : fs::directory_iterator(inDir))
        if (e.is_regular_file() && e.path().extension() == L".png") files.push_back(e.path());
    std::sort(files.begin(), files.end());
    if (files.empty()) Fail("no PNG frames in input directory");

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

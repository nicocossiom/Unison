// Build in an x64 VS developer shell with cl /std:c++20 /EHsc WindowProbe.cpp /link windowsapp.lib d3d11.lib user32.lib
#include <windows.h>
#include <d3d11.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <cstdio>

using namespace winrt;
using namespace winrt::Windows::Graphics::Capture;
using namespace winrt::Windows::Graphics::DirectX;

int wmain(int argc, wchar_t **argv) try
{
    if (argc != 4) return 1;
    FILE *report;
    if (_wfreopen_s(&report, argv[3], L"w", stdout)) return 1;
    setvbuf(stdout, nullptr, _IONBF, 0);
    HWND hwnd = reinterpret_cast<HWND>(_wcstoi64(argv[1], nullptr, 10));
    DWORD owner = 0;
    DWORD pid = wcstoul(argv[2], nullptr, 10);
    if (!GetWindowThreadProcessId(hwnd, &owner) || owner != pid)
    {
        printf("Cannot access sample HWND, error %lu\n", GetLastError());
        return 2;
    }
    puts("Verified sample HWND on the same desktop");
    init_apartment();
    auto factory = get_activation_factory<GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
    GraphicsCaptureItem item{nullptr};
    puts("factory->CreateForWindow");
    check_hresult(factory->CreateForWindow(hwnd, guid_of<GraphicsCaptureItem>(), put_abi(item)));
    com_ptr<ID3D11Device> device;
    com_ptr<ID3D11DeviceContext> context;
    puts("D3D11CreateDevice");
    check_hresult(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                                  nullptr, 0, D3D11_SDK_VERSION, device.put(), nullptr, context.put()));
    com_ptr<::IInspectable> inspectable;
    check_hresult(CreateDirect3D11DeviceFromDXGIDevice(device.as<IDXGIDevice>().get(), inspectable.put()));
    auto size = item.Size();
    printf("Initial size %dx%d\n", size.Width, size.Height);
    if (size.Width <= 0 || size.Height <= 0)
    {
        RECT bounds{};
        check_bool(GetWindowRect(hwnd, &bounds));
        size.Width = bounds.right - bounds.left;
        size.Height = bounds.bottom - bounds.top;
        printf("Using window bounds %dx%d\n", size.Width, size.Height);
    }
    puts("Create frame pool");
    auto pool = Direct3D11CaptureFramePool::CreateFreeThreaded(inspectable.as<Direct3D11::IDirect3DDevice>(),
        DirectXPixelFormat::B8G8R8A8UIntNormalized, 2, size);
    puts("Create capture session");
    auto session = pool.CreateCaptureSession(item);
    puts("Disable cursor");
    session.IsCursorCaptureEnabled(false);
    puts("session.StartCapture");
    session.StartCapture();
    unsigned frames = 0, changes = 0, previous = 0;
    auto end = GetTickCount64() + 3500;
    while (GetTickCount64() < end)
    {
        auto frame = pool.TryGetNextFrame();
        if (!frame) { Sleep(10); continue; }
        com_ptr<ID3D11Texture2D> texture, copy;
        auto access = frame.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
        check_hresult(access->GetInterface(IID_PPV_ARGS(texture.put())));
        D3D11_TEXTURE2D_DESC desc{};
        texture->GetDesc(&desc);
        desc.Usage = D3D11_USAGE_STAGING;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        desc.BindFlags = desc.MiscFlags = 0;
        check_hresult(device->CreateTexture2D(&desc, nullptr, copy.put()));
        context->CopyResource(copy.get(), texture.get());
        D3D11_MAPPED_SUBRESOURCE map{};
        check_hresult(context->Map(copy.get(), 0, D3D11_MAP_READ, 0, &map));
        unsigned hash = 0;
        for (unsigned y = 0; y < desc.Height; ++y)
        {
            auto row = reinterpret_cast<unsigned *>(static_cast<BYTE *>(map.pData) + y * map.RowPitch);
            for (unsigned x = 0; x < desc.Width; ++x) hash = hash * 31 + (row[x] & 0xffffff);
        }
        context->Unmap(copy.get(), 0);
        if (frames++ && hash != previous) ++changes;
        previous = hash;
    }
    printf("WGC frames %u, changed %u, size %dx%d\n", frames, changes, item.Size().Width, item.Size().Height);
    if (changes) puts("WGC success");
    return changes ? 0 : 3;
}
catch (const hresult_error &error)
{
    printf("WGC HRESULT %08x\n", unsigned(error.code().value));
    return 4;
}

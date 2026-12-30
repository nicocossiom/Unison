#include <windows.h>
#include <string>

// This hint must be on the executable. Keep it out of the tray process.
extern "C" __declspec(dllexport) DWORD NvOptimusEnablement = 1;
extern "C" __declspec(dllimport) HRESULT __cdecl OpenAdapterCodec(int, int, int, int, UINT32, void **);
extern "C" __declspec(dllimport) HRESULT __cdecl ResetCodec(void *, int, int, int, int);
extern "C" __declspec(dllimport) HRESULT __cdecl CloseCodec(void *);
extern "C" __declspec(dllimport) HRESULT __cdecl ProcessCodec(void *, const BYTE *, int, LONGLONG, int, int,
                                                            BYTE *, int, int *, LONGLONG *);

struct Frame
{
    LONGLONG ticks;
    int rate, key;
    HRESULT result;
    int length;
    int width, height, fps, reserved;
};
static_assert(sizeof(Frame) == 40);

int wmain(int argc, wchar_t **argv)
{
    if (argc != 9 || FAILED(CoInitializeEx(nullptr, COINIT_MULTITHREADED)))
        return 1;
    const std::wstring name = argv[1];
    int width = _wtoi(argv[3]), height = _wtoi(argv[4]);
    const int capacity = _wtoi(argv[8]);
    if (width <= 0 || height <= 0 || 1LL * width * height > 32000000 || capacity < width * height * 2)
        return 2;
    HANDLE parent = OpenProcess(SYNCHRONIZE, FALSE, _wtoi(argv[2]));
    HANDLE request = OpenEventW(SYNCHRONIZE, FALSE, (name + L".request").c_str());
    HANDLE reply = OpenEventW(EVENT_MODIFY_STATE, FALSE, (name + L".reply").c_str());
    HANDLE mapping = OpenFileMappingW(FILE_MAP_WRITE, FALSE, name.c_str());
    auto frame = static_cast<Frame *>(MapViewOfFile(mapping, FILE_MAP_WRITE, 0, 0, sizeof(Frame) + capacity));
    if (!parent || !request || !reply || !frame)
        return 3;
    void *codec = nullptr;
    frame->result = OpenAdapterCodec(width, height, _wtoi(argv[5]), _wtoi(argv[6]), wcstoul(argv[7], nullptr, 10), &codec);
    HANDLE handles[] = {parent, request};
    // ProcessCodec copies input into an MF sample before writing the encoded output.
    auto data = reinterpret_cast<BYTE *>(frame + 1);
    while (SetEvent(reply) && codec && WaitForMultipleObjects(2, handles, FALSE, INFINITE) == WAIT_OBJECT_0 + 1)
    {
        if (!frame->rate)
            break;
        if (frame->key == -1)
        {
            if (frame->width <= 0 || frame->height <= 0 || frame->fps <= 0 ||
                1LL * frame->width * frame->height * 2 > capacity)
            {
                frame->result = E_INVALIDARG;
                continue;
            }
            frame->result = ResetCodec(codec, frame->width, frame->height, frame->fps, frame->rate);
            if (SUCCEEDED(frame->result))
            {
                width = frame->width;
                height = frame->height;
            }
            continue;
        }
        LONGLONG stamp;
        frame->result = ProcessCodec(codec, data, width * height * 3 / 2, frame->ticks, frame->rate, frame->key,
                                     data, capacity, &frame->length, &stamp);
    }
    if (codec)
        CloseCodec(codec);
    UnmapViewOfFile(frame);
    CoUninitialize();
    return 0;
}

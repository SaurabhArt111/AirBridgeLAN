// AirBridge.ShellExt.dll - "Send with AirBridge" for the File Explorer right-click menu (IExplorerCommand).
//
// Explorer loads this instead of starting AirBridge.exe directly, for two reasons:
//   * Windows 11 only shows IExplorerCommand handlers in its new menu (under "App extensions").
//   * One entry for any number of selected items. When AirBridge is already running, this DLL just drops the selected paths
//     into its inbox; otherwise it also starts AirBridge (with normal rights, no prompt).
//
// The inbox (%LOCALAPPDATA%\AirBridge\inbox\*.txt, UTF-8, one path per line) only pre-selects files.
// Nothing is ever sent from here: the person still has to click a PC in AirBridge.

#ifndef UNICODE
#define UNICODE
#endif
#define _WIN32_WINNT 0x0A00
#include <windows.h>
#include <shlobj.h>
#include <shobjidl.h>
#include <shellapi.h>
#include <shlwapi.h>
#include <new>
#include <string>

// {6E1D9A52-3B7C-4C0E-9F4A-5D2C81B7E6A3} - also in AppxManifest.xml and AirBridge-Integration.ps1
static const CLSID CLSID_AirBridgeSend =
    { 0x6e1d9a52, 0x3b7c, 0x4c0e, { 0x9f, 0x4a, 0x5d, 0x2c, 0x81, 0xb7, 0xe6, 0xa3 } };

static HMODULE g_module;
static long g_refs;

static std::wstring AppExePath()
{
    std::wstring path(MAX_PATH, L'\0');
    for (;;)
    {
        DWORD n = GetModuleFileNameW(g_module, &path[0], static_cast<DWORD>(path.size()));
        if (n == 0) return L"";
        if (n < path.size()) { path.resize(n); break; }
        path.resize(path.size() * 2);
    }
    size_t slash = path.find_last_of(L'\\');
    return path.substr(0, slash + 1) + L"AirBridge.exe";
}

static HRESULT CopyText(const wchar_t* text, LPWSTR* out)
{
    if (!out) return E_POINTER;
    size_t bytes = (wcslen(text) + 1) * sizeof(wchar_t);
    *out = static_cast<LPWSTR>(CoTaskMemAlloc(bytes));
    if (!*out) return E_OUTOFMEMORY;
    memcpy(*out, text, bytes);
    return S_OK;
}

static bool AppIsRunning()
{
    // "Access denied" means it exists but belongs to another user or to an elevated process.
    HANDLE m = OpenMutexW(SYNCHRONIZE, FALSE, L"Global\\AirBridgeLAN.SingleInstance");
    if (m) { CloseHandle(m); return true; }
    return GetLastError() == ERROR_ACCESS_DENIED;
}

/// Writes "<guid>.tmp" and renames it to "<guid>.txt", so AirBridge never reads a half-written list.
static HRESULT DropIntoInbox(const std::string& utf8)
{
    PWSTR local = nullptr;
    HRESULT hr = SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &local);
    if (FAILED(hr)) return hr;
    std::wstring dir(local);
    CoTaskMemFree(local);
    dir += L"\\AirBridge"; CreateDirectoryW(dir.c_str(), nullptr);
    dir += L"\\inbox";     CreateDirectoryW(dir.c_str(), nullptr);

    GUID id; wchar_t name[40];
    if (FAILED(hr = CoCreateGuid(&id))) return hr;
    StringFromGUID2(id, name, 40);
    std::wstring base = dir + L"\\" + name;

    HANDLE f = CreateFileW((base + L".tmp").c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (f == INVALID_HANDLE_VALUE) return HRESULT_FROM_WIN32(GetLastError());
    DWORD written = 0;
    BOOL ok = WriteFile(f, utf8.data(), static_cast<DWORD>(utf8.size()), &written, nullptr) && written == utf8.size();
    CloseHandle(f);
    if (!ok) { DeleteFileW((base + L".tmp").c_str()); return E_FAIL; }
    return MoveFileW((base + L".tmp").c_str(), (base + L".txt").c_str()) ? S_OK : HRESULT_FROM_WIN32(GetLastError());
}

class SendCommand final : public IExplorerCommand
{
    long _ref = 1;
public:
    SendCommand() { InterlockedIncrement(&g_refs); }
    ~SendCommand() { InterlockedDecrement(&g_refs); }

    // IUnknown
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == __uuidof(IExplorerCommand)) { *ppv = static_cast<IExplorerCommand*>(this); AddRef(); return S_OK; }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_ref); }
    IFACEMETHODIMP_(ULONG) Release() override { long r = InterlockedDecrement(&_ref); if (r == 0) delete this; return r; }

    // IExplorerCommand
    IFACEMETHODIMP GetTitle(IShellItemArray*, LPWSTR* name) override { return CopyText(L"Send with AirBridge", name); }
    IFACEMETHODIMP GetIcon(IShellItemArray*, LPWSTR* icon) override { return CopyText((AppExePath() + L",0").c_str(), icon); }
    IFACEMETHODIMP GetToolTip(IShellItemArray*, LPWSTR* tip) override { if (tip) *tip = nullptr; return E_NOTIMPL; }
    IFACEMETHODIMP GetCanonicalName(GUID* id) override { if (!id) return E_POINTER; *id = CLSID_AirBridgeSend; return S_OK; }
    IFACEMETHODIMP GetState(IShellItemArray*, BOOL, EXPCMDSTATE* state) override { if (!state) return E_POINTER; *state = ECS_ENABLED; return S_OK; }
    IFACEMETHODIMP GetFlags(EXPCMDFLAGS* flags) override { if (!flags) return E_POINTER; *flags = ECF_DEFAULT; return S_OK; }
    IFACEMETHODIMP EnumSubCommands(IEnumExplorerCommand** e) override { if (e) *e = nullptr; return E_NOTIMPL; }

    IFACEMETHODIMP Invoke(IShellItemArray* items, IBindCtx*) noexcept override
    {
        try
        {
            if (!items) return S_OK;
            DWORD count = 0;
            HRESULT hr = items->GetCount(&count);
            if (FAILED(hr)) return hr;

            std::string list;
            for (DWORD i = 0; i < count; i++)
            {
                IShellItem* item = nullptr;
                if (FAILED(items->GetItemAt(i, &item))) continue;
                PWSTR path = nullptr;
                if (SUCCEEDED(item->GetDisplayName(SIGDN_FILESYSPATH, &path)) && path)     // skips "This PC", phones, ...
                {
                    int n = WideCharToMultiByte(CP_UTF8, 0, path, -1, nullptr, 0, nullptr, nullptr);
                    if (n > 1)
                    {
                        std::string s(static_cast<size_t>(n), '\0');
                        WideCharToMultiByte(CP_UTF8, 0, path, -1, &s[0], n, nullptr, nullptr);
                        s.back() = '\n';                                                   // replaces the terminating NUL
                        list += s;
                    }
                    CoTaskMemFree(path);
                }
                item->Release();
            }
            if (list.empty()) return S_OK;
            if (FAILED(hr = DropIntoInbox(list))) return hr;

            AllowSetForegroundWindow(ASFW_ANY);          // let AirBridge bring its small send window to the front
            if (AppIsRunning()) return S_OK;

            std::wstring exe = AppExePath();
            SHELLEXECUTEINFOW ex = {};
            ex.cbSize = sizeof(ex);
            ex.fMask = SEE_MASK_NOASYNC;                 // this thread may end right after Invoke
            ex.lpFile = exe.c_str();
            ex.lpParameters = L"--tray";
            ex.nShow = SW_SHOWNORMAL;
            if (!ShellExecuteExW(&ex) && GetLastError() != ERROR_CANCELLED) return HRESULT_FROM_WIN32(GetLastError());
            return S_OK;
        }
        catch (...) { return E_OUTOFMEMORY; }            // never let an exception escape into Explorer
    }
};

class Factory final : public IClassFactory
{
    long _ref = 1;
public:
    Factory() { InterlockedIncrement(&g_refs); }
    ~Factory() { InterlockedDecrement(&g_refs); }
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IClassFactory) { *ppv = static_cast<IClassFactory*>(this); AddRef(); return S_OK; }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_ref); }
    IFACEMETHODIMP_(ULONG) Release() override { long r = InterlockedDecrement(&_ref); if (r == 0) delete this; return r; }
    IFACEMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** ppv) override
    {
        if (ppv) *ppv = nullptr;
        if (outer) return CLASS_E_NOAGGREGATION;
        SendCommand* c = new (std::nothrow) SendCommand();
        if (!c) return E_OUTOFMEMORY;
        HRESULT hr = c->QueryInterface(riid, ppv);
        c->Release();
        return hr;
    }
    IFACEMETHODIMP LockServer(BOOL lock) override { if (lock) InterlockedIncrement(&g_refs); else InterlockedDecrement(&g_refs); return S_OK; }
};

STDAPI DllGetClassObject(REFCLSID clsid, REFIID riid, void** ppv)
{
    if (ppv) *ppv = nullptr;
    if (clsid != CLSID_AirBridgeSend) return CLASS_E_CLASSNOTAVAILABLE;
    Factory* f = new (std::nothrow) Factory();
    if (!f) return E_OUTOFMEMORY;
    HRESULT hr = f->QueryInterface(riid, ppv);
    f->Release();
    return hr;
}

STDAPI DllCanUnloadNow() { return g_refs == 0 ? S_OK : S_FALSE; }

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH) { g_module = module; DisableThreadLibraryCalls(module); }
    return TRUE;
}

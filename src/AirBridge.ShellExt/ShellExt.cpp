// AirBridge.ShellExt.dll - "Send with AirBridge" for the File Explorer right-click menu (IExplorerCommand).
//
// Explorer loads this instead of starting AirBridge.exe directly, for three reasons:
//   * Windows 11 only shows IExplorerCommand handlers in its new menu (under "App extensions").
//   * It opens a list of the devices that AirBridge sees right now, with "Search for more devices" at the end.
//   * One entry for any number of selected items. When AirBridge is already running, this DLL just drops the selected paths
//     into its inbox; otherwise it also starts AirBridge (with normal rights, no prompt).
//
// The inbox (%LOCALAPPDATA%\AirBridge\inbox\*.txt, UTF-8, one path per line) hands over the files. If a device was chosen in the
// list, the first line is "to|<device id>"; AirBridge then sends to it, and the person over there still has to accept.
// The list is %LOCALAPPDATA%\AirBridge\devices.txt, written by AirBridge: "<id> TAB <pc or phone> TAB <name>" per line.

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
#include <utility>
#include <vector>

// {6E1D9A52-3B7C-4C0E-9F4A-5D2C81B7E6A3} - also in AppxManifest.xml and AirBridge-Integration.ps1
static const CLSID CLSID_AirBridgeSend =
    { 0x6e1d9a52, 0x3b7c, 0x4c0e, { 0x9f, 0x4a, 0x5d, 0x2c, 0x81, 0xb7, 0xe6, 0xa3 } };

// {6E1D9A52-3B7C-4C0E-9F4A-5D2C81B7E6A4}: the same without the list, for the classic menu, which does not open submenus of such commands
static const CLSID CLSID_AirBridgeSendPlain =
    { 0x6e1d9a52, 0x3b7c, 0x4c0e, { 0x9f, 0x4a, 0x5d, 0x2c, 0x81, 0xb7, 0xe6, 0xa4 } };

static HMODULE g_module;
static long g_refs;

static std::wstring DataFolder()
{
    PWSTR local = nullptr;
    std::wstring dir;
    if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &local)) && local) dir = std::wstring(local) + L"\\AirBridge";
    CoTaskMemFree(local);
    return dir;
}

static std::wstring ModulePath()
{
    std::wstring path(MAX_PATH, L'\0');
    for (;;)
    {
        DWORD n = GetModuleFileNameW(g_module, &path[0], static_cast<DWORD>(path.size()));
        if (n == 0) return L"";
        if (n < path.size()) { path.resize(n); break; }
        path.resize(path.size() * 2);
    }
    return path;
}

static std::wstring AppExePath()
{
    std::wstring path = ModulePath();
    size_t slash = path.find_last_of(L'\\');
    return slash == std::wstring::npos ? L"" : path.substr(0, slash + 1) + L"AirBridge.exe";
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
    HRESULT hr;
    std::wstring dir = DataFolder();
    if (dir.empty()) return E_FAIL;
    CreateDirectoryW(dir.c_str(), nullptr);
    dir += L"\\inbox"; CreateDirectoryW(dir.c_str(), nullptr);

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

/// Hands the selected items to AirBridge; starts it if it is not running.
static HRESULT SendItems(IShellItemArray* items, const std::string& device)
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
    if (!device.empty()) list = "to|" + device + "\n" + list;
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

struct Device { std::string id; std::wstring name; bool phone; };

static std::wstring Wide(const std::string& s)
{
    int n = MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0);
    std::wstring w(static_cast<size_t>(n > 0 ? n : 0), L'\0');
    if (n > 0) MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), &w[0], n);
    return w;
}

/// The devices AirBridge sees, or its favorites while it is not running.
static std::vector<Device> ReadDevices()
{
    std::vector<Device> r;
    HANDLE f = CreateFileW((DataFolder() + L"\\devices.txt").c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (f == INVALID_HANDLE_VALUE) return r;
    std::string text(16384, '\0');
    DWORD n = 0;
    if (!ReadFile(f, &text[0], static_cast<DWORD>(text.size()), &n, nullptr)) n = 0;
    CloseHandle(f);
    text.resize(n);
    for (size_t at = 0; at < text.size() && r.size() < 10; )
    {
        size_t end = text.find('\n', at);
        if (end == std::string::npos) break;                                       // only complete lines
        std::string line = text.substr(at, end - at);
        at = end + 1;
        size_t a = line.find('\t'), b = a == std::string::npos ? a : line.find('\t', a + 1);
        if (b == std::string::npos || a == 0 || b + 1 >= line.size()) continue;
        r.push_back({ line.substr(0, a), Wide(line.substr(b + 1)), line.compare(a + 1, b - a - 1, "phone") == 0 });
    }
    return r;
}

/// One line of the list.
class DeviceCommand final : public IExplorerCommand
{
    long _ref = 1;
    std::string _id;
    std::wstring _title;
    int _icon;
    EXPCMDFLAGS _flags;
public:
    DeviceCommand(std::string id, std::wstring title, int icon, EXPCMDFLAGS flags) : _id(std::move(id)), _title(std::move(title)), _icon(icon), _flags(flags) { InterlockedIncrement(&g_refs); }
    ~DeviceCommand() { InterlockedDecrement(&g_refs); }
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == __uuidof(IExplorerCommand)) { *ppv = static_cast<IExplorerCommand*>(this); AddRef(); return S_OK; }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_ref); }
    IFACEMETHODIMP_(ULONG) Release() override { long r = InterlockedDecrement(&_ref); if (r == 0) delete this; return r; }
    IFACEMETHODIMP GetTitle(IShellItemArray*, LPWSTR* name) override { return CopyText(_title.c_str(), name); }
    IFACEMETHODIMP GetIcon(IShellItemArray*, LPWSTR* icon) override
    {
        if (!icon) return E_POINTER;
        *icon = nullptr;
        if (_icon == 0) return E_NOTIMPL;
        try { return CopyText((ModulePath() + L",-" + std::to_wstring(_icon)).c_str(), icon); } catch (...) { return E_OUTOFMEMORY; }
    }
    IFACEMETHODIMP GetToolTip(IShellItemArray*, LPWSTR* tip) override { if (tip) *tip = nullptr; return E_NOTIMPL; }
    IFACEMETHODIMP GetCanonicalName(GUID* id) override { if (!id) return E_POINTER; *id = GUID_NULL; return S_OK; }
    IFACEMETHODIMP GetState(IShellItemArray*, BOOL, EXPCMDSTATE* state) override { if (!state) return E_POINTER; *state = ECS_ENABLED; return S_OK; }
    IFACEMETHODIMP GetFlags(EXPCMDFLAGS* flags) override { if (!flags) return E_POINTER; *flags = _flags; return S_OK; }
    IFACEMETHODIMP EnumSubCommands(IEnumExplorerCommand** e) override { if (e) *e = nullptr; return E_NOTIMPL; }
    IFACEMETHODIMP Invoke(IShellItemArray* items, IBindCtx*) noexcept override
    {
        try { return _flags & ECF_ISSEPARATOR ? S_OK : SendItems(items, _id); }
        catch (...) { return E_OUTOFMEMORY; }
    }
};

class DeviceList final : public IEnumExplorerCommand
{
    long _ref = 1;
    std::vector<IExplorerCommand*> _items;
    size_t _at = 0;

    void Add(std::string id, std::wstring title, int icon, EXPCMDFLAGS flags)
    {
        _items.reserve(_items.size() + 1);
        _items.push_back(new DeviceCommand(std::move(id), std::move(title), icon, flags));
    }
public:
    DeviceList() { InterlockedIncrement(&g_refs); }
    ~DeviceList() { for (auto* c : _items) c->Release(); InterlockedDecrement(&g_refs); }
    void Fill()
    {
        for (auto& d : ReadDevices()) Add(d.id, d.name, d.phone ? 102 : 101, ECF_DEFAULT);
        if (!_items.empty()) Add("", L"", 0, ECF_ISSEPARATOR);
        Add("", L"Search for more devices", 103, ECF_DEFAULT);
    }
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == __uuidof(IEnumExplorerCommand)) { *ppv = static_cast<IEnumExplorerCommand*>(this); AddRef(); return S_OK; }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_ref); }
    IFACEMETHODIMP_(ULONG) Release() override { long r = InterlockedDecrement(&_ref); if (r == 0) delete this; return r; }
    IFACEMETHODIMP Next(ULONG count, IExplorerCommand** out, ULONG* fetched) override
    {
        if (!out) return E_POINTER;
        ULONG n = 0;
        for (; n < count && _at < _items.size(); n++, _at++) { out[n] = _items[_at]; out[n]->AddRef(); }
        for (ULONG i = n; i < count; i++) out[i] = nullptr;
        if (fetched) *fetched = n;
        return n == count ? S_OK : S_FALSE;
    }
    IFACEMETHODIMP Skip(ULONG count) override { size_t left = _items.size() - _at; _at += count < left ? count : left; return count <= left ? S_OK : S_FALSE; }
    IFACEMETHODIMP Reset() override { _at = 0; return S_OK; }
    IFACEMETHODIMP Clone(IEnumExplorerCommand** e) override { if (e) *e = nullptr; return E_NOTIMPL; }
};

class SendCommand final : public IExplorerCommand
{
    long _ref = 1;
    const bool _plain;
public:
    explicit SendCommand(bool plain) : _plain(plain) { InterlockedIncrement(&g_refs); }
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
    IFACEMETHODIMP GetCanonicalName(GUID* id) override { if (!id) return E_POINTER; *id = _plain ? CLSID_AirBridgeSendPlain : CLSID_AirBridgeSend; return S_OK; }
    IFACEMETHODIMP GetState(IShellItemArray*, BOOL, EXPCMDSTATE* state) override { if (!state) return E_POINTER; *state = ECS_ENABLED; return S_OK; }
    IFACEMETHODIMP GetFlags(EXPCMDFLAGS* flags) override { if (!flags) return E_POINTER; *flags = _plain ? ECF_DEFAULT : ECF_HASSUBCOMMANDS; return S_OK; }
    IFACEMETHODIMP EnumSubCommands(IEnumExplorerCommand** e) noexcept override
    {
        if (!e) return E_POINTER;
        *e = nullptr;
        if (_plain) return E_NOTIMPL;
        DeviceList* list = new (std::nothrow) DeviceList();
        if (!list) return E_OUTOFMEMORY;
        try { list->Fill(); } catch (...) { list->Release(); return E_OUTOFMEMORY; }
        *e = list;
        return S_OK;
    }

    IFACEMETHODIMP Invoke(IShellItemArray* items, IBindCtx*) noexcept override
    {
        try { return SendItems(items, ""); }
        catch (...) { return E_OUTOFMEMORY; }            // never let an exception escape into Explorer
    }
};

class Factory final : public IClassFactory
{
    long _ref = 1;
    const bool _plain;
public:
    explicit Factory(bool plain) : _plain(plain) { InterlockedIncrement(&g_refs); }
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
        SendCommand* c = new (std::nothrow) SendCommand(_plain);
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
    if (clsid != CLSID_AirBridgeSend && clsid != CLSID_AirBridgeSendPlain) return CLASS_E_CLASSNOTAVAILABLE;
    Factory* f = new (std::nothrow) Factory(clsid == CLSID_AirBridgeSendPlain);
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

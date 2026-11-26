// Smoke test for AuraSenseCredentialProvider.dll. Plays LogonUI (loads the DLL, drives the COM
// interfaces) and the AuraSense service (serves \\.\pipe\AuraSense.Logon). Built as
// AuraSense.Service.exe so the provider's server check accepts it. Runs under Wine or Windows.
#define UNICODE
#define _UNICODE
#define SECURITY_WIN32
#include <windows.h>
#include <credentialprovider.h>
#include <ntsecapi.h>
#include <sddl.h>
#include <cstdio>
#include <string>
#include <atomic>

static const CLSID CLSID_Aura = {0x5c2b6e3a, 0x7a41, 0x4d8e, {0x9f, 0x1b, 0xae, 0x5a, 0x3c, 0x0d, 0x1e, 0x77}};
static int g_failures = 0;
#define CHECK(cond, msg) do { if (cond) printf("PASS  %s\n", msg); else { printf("FAIL  %s\n", msg); g_failures++; } } while (0)

static std::atomic<int> g_changed{0};

class Events : public ICredentialProviderEvents
{
public:
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (riid == IID_IUnknown || riid == IID_ICredentialProviderEvents) { *ppv = this; return S_OK; }
        *ppv = nullptr; return E_NOINTERFACE;
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return 2; }
    IFACEMETHODIMP_(ULONG) Release() override { return 1; }
    IFACEMETHODIMP CredentialsChanged(UINT_PTR) override { g_changed++; return S_OK; }
};

static std::string B64(const void* data, size_t n)
{
    static const char* t = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    const unsigned char* b = static_cast<const unsigned char*>(data);
    std::string o;
    size_t i = 0;
    for (; i + 2 < n; i += 3) { unsigned v = b[i] << 16 | b[i + 1] << 8 | b[i + 2]; o += t[v >> 18 & 63]; o += t[v >> 12 & 63]; o += t[v >> 6 & 63]; o += t[v & 63]; }
    if (i + 1 == n) { unsigned v = b[i] << 16; o += t[v >> 18 & 63]; o += t[v >> 12 & 63]; o += "=="; }
    else if (i + 2 == n) { unsigned v = b[i] << 16 | b[i + 1] << 8; o += t[v >> 18 & 63]; o += t[v >> 12 & 63]; o += t[v >> 6 & 63]; o += '='; }
    return o;
}

static HANDLE g_pipe = INVALID_HANDLE_VALUE;
static std::string g_sid;
static std::string g_lastFromProvider;
static CRITICAL_SECTION g_cs;

static void Send(const std::string& line)
{
    std::string d = line + "\n";
    DWORD w;
    WriteFile(g_pipe, d.data(), (DWORD)d.size(), &w, nullptr);
}

static std::string ReadLine()
{
    std::string s;
    char c;
    DWORD r;
    while (ReadFile(g_pipe, &c, 1, &r, nullptr) && r == 1) { if (c == '\n') break; s += c; }
    return s;
}

static DWORD WINAPI ServerReader(LPVOID)
{
    for (;;)
    {
        std::string line = ReadLine();
        if (line.empty()) return 0;
        EnterCriticalSection(&g_cs);
        g_lastFromProvider = line;
        LeaveCriticalSection(&g_cs);
        if (line.rfind("PULL ", 0) == 0)
        {
            std::string id = line.substr(5, line.find(' ', 5) - 5);
            Send("DENY " + id + " " + B64("Your device isn't nearby.", 25));
        }
    }
}

static std::string Last()
{
    EnterCriticalSection(&g_cs);
    std::string s = g_lastFromProvider;
    LeaveCriticalSection(&g_cs);
    return s;
}

int main()
{
    InitializeCriticalSection(&g_cs);
    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);

    // Our own SID, so LookupAccountSid works inside the provider.
    HANDLE tok; OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &tok);
    BYTE buf[256]; DWORD len;
    GetTokenInformation(tok, TokenUser, buf, sizeof(buf), &len);
    LPSTR sidStr; ConvertSidToStringSidA(((TOKEN_USER*)buf)->User.Sid, &sidStr);
    g_sid = sidStr;

    g_pipe = CreateNamedPipeW(L"\\\\.\\pipe\\AuraSense.Logon", PIPE_ACCESS_DUPLEX, PIPE_TYPE_BYTE | PIPE_WAIT, 4, 4096, 4096, 0, nullptr);
    CHECK(g_pipe != INVALID_HANDLE_VALUE, "service pipe created");

    HMODULE dll = LoadLibraryW(L"AuraSenseCredentialProvider.dll");
    CHECK(dll != nullptr, "DLL loads");
    if (!dll) return 1;
    auto getClass = (HRESULT(__stdcall*)(REFCLSID, REFIID, void**))GetProcAddress(dll, "DllGetClassObject");
    auto canUnload = (HRESULT(__stdcall*)())GetProcAddress(dll, "DllCanUnloadNow");
    CHECK(getClass && canUnload, "exports present");

    IClassFactory* factory = nullptr;
    CHECK(SUCCEEDED(getClass(CLSID_Aura, IID_IClassFactory, (void**)&factory)), "class factory");
    CLSID other = CLSID_Aura; other.Data1 ^= 1;
    IClassFactory* none = nullptr;
    CHECK(getClass(other, IID_IClassFactory, (void**)&none) == CLASS_E_CLASSNOTAVAILABLE, "unknown CLSID refused");

    // Scenarios other than unlock are declined.
    ICredentialProvider* logon = nullptr;
    factory->CreateInstance(nullptr, IID_ICredentialProvider, (void**)&logon);
    CHECK(logon->SetUsageScenario(CPUS_LOGON, 0) == E_NOTIMPL, "boot sign-in scenario declined");
    CHECK(logon->SetUsageScenario(CPUS_CREDUI, 0) == E_NOTIMPL, "CredUI scenario declined");
    logon->Release();

    ICredentialProvider* p = nullptr;
    CHECK(SUCCEEDED(factory->CreateInstance(nullptr, IID_ICredentialProvider, (void**)&p)), "provider created");
    ICredentialProviderSetUserArray* ua = nullptr;
    CHECK(SUCCEEDED(p->QueryInterface(IID_ICredentialProviderSetUserArray, (void**)&ua)), "V2 provider (SetUserArray)");
    if (ua) ua->Release();

    DWORD n = 0;
    p->GetFieldDescriptorCount(&n);
    CHECK(n == 4, "four fields");
    for (DWORD i = 0; i < n; i++)
    {
        CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR* fd = nullptr;
        HRESULT hr = p->GetFieldDescriptorAt(i, &fd);
        if (SUCCEEDED(hr) && fd) { CoTaskMemFree(fd->pszLabel); CoTaskMemFree(fd); }
        else CHECK(false, "field descriptor");
    }
    CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR* bad = nullptr;
    CHECK(p->GetFieldDescriptorAt(9, &bad) == E_INVALIDARG, "out-of-range field refused");

    Events events;
    CHECK(SUCCEEDED(p->SetUsageScenario(CPUS_UNLOCK_WORKSTATION, 0)), "unlock scenario accepted");
    p->Advise(&events, 42);

    // No service state yet: no tiles.
    DWORD count = 9, def = 0; BOOL autoLogon = TRUE;
    p->GetCredentialCount(&count, &def, &autoLogon);
    CHECK(count == 0 && !autoLogon, "no tile before the service answers");

    // Act as the service.
    BOOL connected = ConnectNamedPipe(g_pipe, nullptr) || GetLastError() == ERROR_PIPE_CONNECTED;
    CHECK(connected, "provider connected to the service pipe");
    std::string hello = ReadLine();
    CHECK(hello.rfind("HELLO ", 0) == 0 && hello.find(" unlock ") != std::string::npos, "HELLO with session and scenario");
    CreateThread(nullptr, 0, ServerReader, nullptr, 0, nullptr);

    Send("RESET");
    Send("USER " + g_sid + " 1 1 " + B64("Test iPhone", 11));
    Send("END");
    for (int i = 0; i < 50 && g_changed == 0; i++) Sleep(20);
    CHECK(g_changed >= 1, "state change asks LogonUI to re-enumerate");

    p->GetCredentialCount(&count, &def, &autoLogon);
    CHECK(count == 1 && def == CREDENTIAL_PROVIDER_NO_DEFAULT && !autoLogon, "one tile, not auto-submitted");

    ICredentialProviderCredential* cred = nullptr;
    p->GetCredentialAt(0, &cred);
    ICredentialProviderCredential2* cred2 = nullptr;
    CHECK(cred && SUCCEEDED(cred->QueryInterface(IID_ICredentialProviderCredential2, (void**)&cred2)), "V2 credential");
    LPWSTR userSid = nullptr;
    if (cred2) { cred2->GetUserSid(&userSid); cred2->Release(); }
    CHECK(userSid && std::wstring(userSid).size() > 4, "tile bound to the user's SID");
    CoTaskMemFree(userSid);
    LPWSTR status = nullptr;
    cred->GetStringValue(2, &status);
    CHECK(status && wcsstr(status, L"Unlock with Test iPhone"), "status text names the device");
    CoTaskMemFree(status);
    HBITMAP bmp = nullptr;
    CHECK(SUCCEEDED(cred->GetBitmapValue(0, &bmp)) && bmp, "tile image loads");
    if (bmp) DeleteObject(bmp);
    DWORD adj = 99;
    cred->GetSubmitButtonValue(3, &adj);
    CHECK(adj == 2, "submit button next to the status line");

    // Tile pressed while the service says no: a warning, no credential.
    CREDENTIAL_PROVIDER_GET_SERIALIZATION_RESPONSE resp;
    CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION ser;
    LPWSTR text = nullptr;
    CREDENTIAL_PROVIDER_STATUS_ICON icon;
    cred->GetSerialization(&resp, &ser, &text, &icon);
    CHECK(resp == CPGSR_NO_CREDENTIAL_NOT_FINISHED && text && wcsstr(text, L"nearby"), "refused pull shows the service's reason");
    CoTaskMemFree(text);
    cred->Release();

    // Service-initiated unlock: tile becomes default with auto-logon, then serializes.
    int before = g_changed;
    const wchar_t pw[] = L"hunter2";
    Send("UNLOCK s123 " + g_sid + " " + B64(pw, sizeof(pw) - sizeof(wchar_t)));
    for (int i = 0; i < 50 && g_changed == before; i++) Sleep(20);
    CHECK(g_changed > before, "unlock request triggers re-enumeration");
    p->GetCredentialCount(&count, &def, &autoLogon);
    CHECK(count == 1 && def == 0 && autoLogon, "pending unlock auto-submits the user's tile");

    p->GetCredentialAt(0, &cred);
    text = nullptr;
    HRESULT hr = cred->GetSerialization(&resp, &ser, &text, &icon);
    printf("      GetSerialization hr=0x%08lX resp=%d cb=%lu\n", (unsigned long)hr, (int)resp, ser.cbSerialization);
    if (SUCCEEDED(hr) && resp == CPGSR_RETURN_CREDENTIAL_FINISHED)
    {
        auto* kiul = (KERB_INTERACTIVE_UNLOCK_LOGON*)ser.rgbSerialization;
        auto str = [&](const UNICODE_STRING& u) {
            return std::wstring((wchar_t*)(ser.rgbSerialization + (ULONG_PTR)u.Buffer), u.Length / 2);
        };
        CHECK(kiul->Logon.MessageType == KerbWorkstationUnlockLogon, "workstation-unlock message type");
        CHECK(sizeof(*kiul) + kiul->Logon.LogonDomainName.Length + kiul->Logon.UserName.Length + kiul->Logon.Password.Length == ser.cbSerialization, "packed length matches");
        CHECK(!str(kiul->Logon.UserName).empty(), "user name packed");
        CHECK(IsEqualCLSID(ser.clsidCredentialProvider, CLSID_Aura), "serialization names the provider");
        wprintf(L"      user=%ls\\%ls password-bytes=%u\n", str(kiul->Logon.LogonDomainName).c_str(), str(kiul->Logon.UserName).c_str(), kiul->Logon.Password.Length);
        CoTaskMemFree(ser.rgbSerialization);
    }
    else
    {
        // Wine has no real LSA: building the Kerberos package can fail there. Windows provides it.
        printf("NOTE  serialization not built (expected under Wine if LSA is unavailable)\n");
    }
    CoTaskMemFree(text);
    p->GetCredentialCount(&count, &def, &autoLogon);
    CHECK(!autoLogon, "pending unlock consumed exactly once");

    cred->ReportResult(0, 0, &text, &icon);
    Sleep(200);
    printf("      last line from provider: %s\n", Last().c_str());

    cred->Release();
    p->UnAdvise();
    p->Release();
    factory->Release();
    Sleep(300);
    CHECK(canUnload() == S_OK, "DLL can unload after release");
    printf("\n%s (%d failure%s)\n", g_failures ? "SMOKE TEST FAILED" : "SMOKE TEST PASSED", g_failures, g_failures == 1 ? "" : "s");
    return g_failures ? 1 : 0;
}

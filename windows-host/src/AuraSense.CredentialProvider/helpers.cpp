// Serialization and utility helpers for the AuraSense credential provider.
// The KERB_INTERACTIVE_UNLOCK_LOGON packing follows the layout used by Microsoft's
// credential provider samples: strings are copied after the struct and their Buffer
// fields become offsets relative to the start of the struct.
#include "common.h"
#include <cstdarg>
#include <cstdio>

HRESULT FieldDescriptorCoAllocCopy(const CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR& src, CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR** dst)
{
    *dst = nullptr;
    auto* d = static_cast<CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR*>(CoTaskMemAlloc(sizeof(CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR)));
    if (!d) return E_OUTOFMEMORY;
    ZeroMemory(d, sizeof(*d));
    d->dwFieldID = src.dwFieldID;
    d->cpft = src.cpft;
    d->guidFieldType = src.guidFieldType;
    if (src.pszLabel)
    {
        HRESULT hr = SHStrDupW(src.pszLabel, &d->pszLabel);
        if (FAILED(hr))
        {
            CoTaskMemFree(d);
            return hr;
        }
    }
    *dst = d;
    return S_OK;
}

static void InitUnicodeString(const std::wstring& s, UNICODE_STRING* us)
{
    us->Length = static_cast<USHORT>(s.size() * sizeof(wchar_t));
    us->MaximumLength = us->Length;
    us->Buffer = const_cast<PWSTR>(s.c_str());
}

static HRESULT RetrieveNegotiateAuthPackage(ULONG* package)
{
    HANDLE lsa = nullptr;
    NTSTATUS status = LsaConnectUntrusted(&lsa);
    if (status != 0) return HRESULT_FROM_NT(status);
    LSA_STRING name;
    char negotiate[] = "Negotiate";
    name.Buffer = negotiate;
    name.Length = static_cast<USHORT>(strlen(negotiate));
    name.MaximumLength = name.Length + 1;
    ULONG pkg = 0;
    status = LsaLookupAuthenticationPackage(lsa, &name, &pkg);
    LsaDeregisterLogonProcess(lsa);
    if (status != 0) return HRESULT_FROM_NT(status);
    *package = pkg;
    return S_OK;
}

// LogonUI expects the password protected with CredProtect outside the CredUI scenario.
static std::wstring ProtectPassword(const std::wstring& password)
{
    if (password.empty()) return password;
    CRED_PROTECTION_TYPE type;
    std::wstring copy = password;
    if (CredIsProtectedW(&copy[0], &type) && type != CredUnprotected) return copy;

    DWORD needed = 0;
    CredProtectW(FALSE, &copy[0], static_cast<DWORD>(copy.size() + 1), nullptr, &needed, nullptr);
    if (GetLastError() != ERROR_INSUFFICIENT_BUFFER || needed == 0) return copy;
    std::wstring protectedBuf(needed, L'\0');
    if (!CredProtectW(FALSE, &copy[0], static_cast<DWORD>(copy.size() + 1), &protectedBuf[0], &needed, nullptr))
    {
        SecureZeroString(protectedBuf);
        return copy; // LSA also accepts an unprotected password.
    }
    SecureZeroString(copy);
    protectedBuf.resize(wcslen(protectedBuf.c_str()));
    return protectedBuf;
}

HRESULT BuildUnlockSerialization(CREDENTIAL_PROVIDER_USAGE_SCENARIO cpus, const std::wstring& qualifiedUser,
                                 const std::wstring& password, CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* pcpcs)
{
    std::wstring domain, user;
    size_t slash = qualifiedUser.find(L'\\');
    if (slash == std::wstring::npos)
    {
        wchar_t computer[MAX_COMPUTERNAME_LENGTH + 1] = {};
        DWORD n = ARRAYSIZE(computer);
        GetComputerNameW(computer, &n);
        domain = computer;
        user = qualifiedUser;
    }
    else
    {
        domain = qualifiedUser.substr(0, slash);
        user = qualifiedUser.substr(slash + 1);
    }

    std::wstring pw = ProtectPassword(password);

    KERB_INTERACTIVE_UNLOCK_LOGON in;
    ZeroMemory(&in, sizeof(in));
    KERB_INTERACTIVE_LOGON* kil = &in.Logon;
    kil->MessageType = (cpus == CPUS_UNLOCK_WORKSTATION) ? KerbWorkstationUnlockLogon : KerbInteractiveLogon;
    InitUnicodeString(domain, &kil->LogonDomainName);
    InitUnicodeString(user, &kil->UserName);
    InitUnicodeString(pw, &kil->Password);

    DWORD cb = sizeof(in) + kil->LogonDomainName.Length + kil->UserName.Length + kil->Password.Length;
    auto* out = static_cast<KERB_INTERACTIVE_UNLOCK_LOGON*>(CoTaskMemAlloc(cb));
    if (!out)
    {
        SecureZeroString(pw);
        return E_OUTOFMEMORY;
    }
    ZeroMemory(out, cb);
    BYTE* buffer = reinterpret_cast<BYTE*>(out) + sizeof(*out);
    KERB_INTERACTIVE_LOGON* kilOut = &out->Logon;
    kilOut->MessageType = kil->MessageType;

    auto pack = [&](const UNICODE_STRING& src, UNICODE_STRING* dst) {
        dst->Length = src.Length;
        dst->MaximumLength = src.Length;
        if (src.Length) CopyMemory(buffer, src.Buffer, src.Length);
        dst->Buffer = reinterpret_cast<PWSTR>(buffer - reinterpret_cast<BYTE*>(out));
        buffer += src.Length;
    };
    pack(kil->LogonDomainName, &kilOut->LogonDomainName);
    pack(kil->UserName, &kilOut->UserName);
    pack(kil->Password, &kilOut->Password);
    SecureZeroString(pw);

    ULONG package = 0;
    HRESULT hr = RetrieveNegotiateAuthPackage(&package);
    if (FAILED(hr))
    {
        SecureZeroMemory(out, cb);
        CoTaskMemFree(out);
        return hr;
    }
    pcpcs->ulAuthenticationPackage = package;
    pcpcs->clsidCredentialProvider = CLSID_AuraSenseProvider;
    pcpcs->cbSerialization = cb;
    pcpcs->rgbSerialization = reinterpret_cast<BYTE*>(out);
    return S_OK;
}

std::wstring QualifiedNameFromSid(const std::wstring& sidText)
{
    PSID sid = nullptr;
    if (!ConvertStringSidToSidW(sidText.c_str(), &sid)) return L"";
    wchar_t name[256] = {}, domain[256] = {};
    DWORD cn = ARRAYSIZE(name), cd = ARRAYSIZE(domain);
    SID_NAME_USE use;
    std::wstring result;
    if (LookupAccountSidW(nullptr, sid, name, &cn, domain, &cd, &use))
        result = std::wstring(domain) + L"\\" + name;
    LocalFree(sid);
    return result;
}

std::string WideToUtf8(const std::wstring& w)
{
    if (w.empty()) return {};
    int n = WideCharToMultiByte(CP_UTF8, 0, w.c_str(), static_cast<int>(w.size()), nullptr, 0, nullptr, nullptr);
    std::string s(n, '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.c_str(), static_cast<int>(w.size()), &s[0], n, nullptr, nullptr);
    return s;
}

std::wstring Utf8ToWide(const std::string& s)
{
    if (s.empty()) return {};
    int n = MultiByteToWideChar(CP_UTF8, 0, s.c_str(), static_cast<int>(s.size()), nullptr, 0);
    std::wstring w(n, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.c_str(), static_cast<int>(s.size()), &w[0], n);
    return w;
}

static int B64Value(char c)
{
    if (c >= 'A' && c <= 'Z') return c - 'A';
    if (c >= 'a' && c <= 'z') return c - 'a' + 26;
    if (c >= '0' && c <= '9') return c - '0' + 52;
    if (c == '+' || c == '-') return 62;
    if (c == '/' || c == '_') return 63;
    return -1;
}

bool Base64Decode(const std::string& in, std::vector<BYTE>& out)
{
    out.clear();
    unsigned int acc = 0;
    int bits = 0;
    for (char c : in)
    {
        if (c == '=') break;
        int v = B64Value(c);
        if (v < 0) return false;
        acc = (acc << 6) | static_cast<unsigned int>(v);
        bits += 6;
        if (bits >= 8)
        {
            bits -= 8;
            out.push_back(static_cast<BYTE>((acc >> bits) & 0xFF));
        }
    }
    return true;
}

std::string Base64Encode(const std::wstring& utf16)
{
    std::string bytes = WideToUtf8(utf16);
    static const char* table = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    std::string out;
    size_t i = 0;
    for (; i + 2 < bytes.size(); i += 3)
    {
        unsigned v = (static_cast<BYTE>(bytes[i]) << 16) | (static_cast<BYTE>(bytes[i + 1]) << 8) | static_cast<BYTE>(bytes[i + 2]);
        out += table[(v >> 18) & 63]; out += table[(v >> 12) & 63]; out += table[(v >> 6) & 63]; out += table[v & 63];
    }
    if (i + 1 == bytes.size())
    {
        unsigned v = static_cast<BYTE>(bytes[i]) << 16;
        out += table[(v >> 18) & 63]; out += table[(v >> 12) & 63]; out += "==";
    }
    else if (i + 2 == bytes.size())
    {
        unsigned v = (static_cast<BYTE>(bytes[i]) << 16) | (static_cast<BYTE>(bytes[i + 1]) << 8);
        out += table[(v >> 18) & 63]; out += table[(v >> 12) & 63]; out += table[(v >> 6) & 63]; out += '=';
    }
    return out;
}

void SecureZeroString(std::wstring& s)
{
    if (!s.empty()) SecureZeroMemory(&s[0], s.size() * sizeof(wchar_t));
    s.clear();
}

// Diagnostic log (never contains secrets): %ProgramData%\AuraSense\credential-provider.log
void AuraLog(const wchar_t* fmt, ...)
{
    wchar_t line[512];
    va_list args;
    va_start(args, fmt);
    _vsnwprintf(line, ARRAYSIZE(line) - 1, fmt, args);
    va_end(args);
    line[ARRAYSIZE(line) - 1] = 0;
    OutputDebugStringW(L"[AuraSense CP] ");
    OutputDebugStringW(line);
    OutputDebugStringW(L"\n");

    wchar_t path[MAX_PATH];
    DWORD n = ExpandEnvironmentStringsW(L"%ProgramData%\\AuraSense\\credential-provider.log", path, MAX_PATH);
    if (n == 0 || n > MAX_PATH) return;
    HANDLE f = CreateFileW(path, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (f == INVALID_HANDLE_VALUE) return;
    LARGE_INTEGER size;
    if (GetFileSizeEx(f, &size) && size.QuadPart > 512 * 1024)
    {
        CloseHandle(f);
        return; // keep the log small; the service log is the main record
    }
    SYSTEMTIME st;
    GetLocalTime(&st);
    wchar_t stamped[600];
    int len = _snwprintf(stamped, ARRAYSIZE(stamped) - 1, L"%04u-%02u-%02u %02u:%02u:%02u %ls\r\n",
                         st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond, line);
    if (len > 0)
    {
        std::string utf8 = WideToUtf8(std::wstring(stamped, len));
        DWORD written;
        WriteFile(f, utf8.data(), static_cast<DWORD>(utf8.size()), &written, nullptr);
    }
    CloseHandle(f);
}

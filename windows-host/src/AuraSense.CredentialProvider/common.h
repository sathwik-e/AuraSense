// AuraSense credential provider: shared declarations.
//
// LogonUI loads this DLL on the Windows lock screen. It talks to the AuraSense service over
// \\.\pipe\AuraSense.Logon (SYSTEM only). When the service says "unlock", the provider hands LogonUI
// a KERB_INTERACTIVE_UNLOCK_LOGON for the locked user, exactly like a smart-card or Windows Hello
// provider would. It never stores a password; it only relays the one the service sends for a request.
#pragma once

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif
#ifndef SECURITY_WIN32
#define SECURITY_WIN32
#endif

#include <windows.h>
#include <unknwn.h>
#include <credentialprovider.h>
#include <ntsecapi.h>
#include <wincred.h>
#include <shlwapi.h>
#include <propkey.h>
#include <sddl.h>
#include <string>
#include <vector>

// {5C2B6E3A-7A41-4D8E-9F1B-AE5A3C0D1E77}
static const CLSID CLSID_AuraSenseProvider = {0x5c2b6e3a, 0x7a41, 0x4d8e, {0x9f, 0x1b, 0xae, 0x5a, 0x3c, 0x0d, 0x1e, 0x77}};

#define IDB_TILE_IMAGE 101

extern HINSTANCE g_hinst;
void DllAddRef();
void DllRelease();

// Fields shown on the AuraSense tile.
enum AURA_FIELD_ID
{
    AFI_TILEIMAGE = 0,
    AFI_LABEL = 1,
    AFI_STATUS = 2,
    AFI_SUBMIT = 3,
    AFI_NUM_FIELDS = 4,
};

struct FIELD_STATE_PAIR
{
    CREDENTIAL_PROVIDER_FIELD_STATE cpfs;
    CREDENTIAL_PROVIDER_FIELD_INTERACTIVE_STATE cpfis;
};

// Per-user state pushed by the service.
struct AuraUserState
{
    std::wstring sid;
    bool hasSecret = false;
    bool present = false;
    std::wstring deviceName;
};

// Helpers (helpers.cpp)
HRESULT FieldDescriptorCoAllocCopy(const CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR& src, CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR** dst);
HRESULT BuildUnlockSerialization(CREDENTIAL_PROVIDER_USAGE_SCENARIO cpus, const std::wstring& qualifiedUser,
                                 const std::wstring& password, CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* pcpcs);
std::wstring QualifiedNameFromSid(const std::wstring& sid);
std::string WideToUtf8(const std::wstring& w);
std::wstring Utf8ToWide(const std::string& s);
bool Base64Decode(const std::string& in, std::vector<BYTE>& out);
std::string Base64Encode(const std::wstring& utf16);
void SecureZeroString(std::wstring& s);
void AuraLog(const wchar_t* fmt, ...);

// The AuraSense credential provider and its per-user credential (tile).
#include "provider.h"
#include <new>

// From shlguid.h (not shipped by every SDK flavour).
static const GUID kCPFG_CREDENTIAL_PROVIDER_LOGO = {0x2d837775, 0xf6cd, 0x464e, {0xa7, 0x45, 0x48, 0x2f, 0xd0, 0xb4, 0x74, 0x93}};
static const GUID kCPFG_CREDENTIAL_PROVIDER_LABEL = {0x286bbff3, 0xbad4, 0x438f, {0xb0, 0x07, 0x79, 0xb7, 0x26, 0x7c, 0x3d, 0x48}};
static const PROPERTYKEY kPKEY_QualifiedUserName = {{0xda520e51, 0xf4e9, 0x4739, {0xac, 0x82, 0x02, 0xe0, 0xa9, 0x5c, 0x90, 0x30}}, 100};

static const CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR kFields[AFI_NUM_FIELDS] = {
    {AFI_TILEIMAGE, CPFT_TILE_IMAGE, const_cast<LPWSTR>(L"AuraSense"), kCPFG_CREDENTIAL_PROVIDER_LOGO},
    {AFI_LABEL, CPFT_SMALL_TEXT, const_cast<LPWSTR>(L"AuraSense"), kCPFG_CREDENTIAL_PROVIDER_LABEL},
    {AFI_STATUS, CPFT_SMALL_TEXT, const_cast<LPWSTR>(L"Status"), GUID_NULL},
    {AFI_SUBMIT, CPFT_SUBMIT_BUTTON, const_cast<LPWSTR>(L"Unlock"), GUID_NULL},
};

static const FIELD_STATE_PAIR kFieldStates[AFI_NUM_FIELDS] = {
    {CPFS_DISPLAY_IN_BOTH, CPFIS_NONE},
    {CPFS_HIDDEN, CPFIS_NONE},
    {CPFS_DISPLAY_IN_SELECTED_TILE, CPFIS_NONE},
    {CPFS_DISPLAY_IN_SELECTED_TILE, CPFIS_NONE},
};

// MARK: - Credential

AuraCredential::AuraCredential(AuraProvider*, std::shared_ptr<ServiceLink> link, CREDENTIAL_PROVIDER_USAGE_SCENARIO cpus,
                               const AuraUserState& state, const std::wstring& qualifiedName)
    : _link(std::move(link)), _cpus(cpus), _state(state), _qualifiedName(qualifiedName)
{
    DllAddRef();
}

AuraCredential::~AuraCredential()
{
    if (_events) _events->Release();
    DllRelease();
}

IFACEMETHODIMP_(ULONG) AuraCredential::AddRef() { return InterlockedIncrement(&_ref); }

IFACEMETHODIMP_(ULONG) AuraCredential::Release()
{
    LONG r = InterlockedDecrement(&_ref);
    if (r == 0) delete this;
    return r;
}

IFACEMETHODIMP AuraCredential::QueryInterface(REFIID riid, void** ppv)
{
    if (!ppv) return E_INVALIDARG;
    *ppv = nullptr;
    if (riid == IID_IUnknown || riid == IID_ICredentialProviderCredential || riid == IID_ICredentialProviderCredential2)
    {
        *ppv = static_cast<ICredentialProviderCredential2*>(this);
        AddRef();
        return S_OK;
    }
    return E_NOINTERFACE;
}

IFACEMETHODIMP AuraCredential::Advise(ICredentialProviderCredentialEvents* pcpce)
{
    if (_events) _events->Release();
    _events = pcpce;
    if (_events) _events->AddRef();
    return S_OK;
}

IFACEMETHODIMP AuraCredential::UnAdvise()
{
    if (_events) _events->Release();
    _events = nullptr;
    return S_OK;
}

// Selecting the tile never submits by itself; the user presses Unlock (or AuraSense auto-submits).
IFACEMETHODIMP AuraCredential::SetSelected(BOOL* pbAutoLogon)
{
    if (pbAutoLogon) *pbAutoLogon = FALSE;
    return S_OK;
}

IFACEMETHODIMP AuraCredential::SetDeselected() { return S_OK; }

IFACEMETHODIMP AuraCredential::GetFieldState(DWORD id, CREDENTIAL_PROVIDER_FIELD_STATE* pcpfs, CREDENTIAL_PROVIDER_FIELD_INTERACTIVE_STATE* pcpfis)
{
    if (id >= AFI_NUM_FIELDS || !pcpfs || !pcpfis) return E_INVALIDARG;
    *pcpfs = kFieldStates[id].cpfs;
    *pcpfis = kFieldStates[id].cpfis;
    return S_OK;
}

std::wstring AuraCredential::StatusText() const
{
    std::wstring device = _state.deviceName.empty() ? L"your device" : _state.deviceName;
    if (_state.present) return L"Unlock with " + device;
    return L"Waiting for " + device + L"\x2026 bring it closer, or use your PIN.";
}

IFACEMETHODIMP AuraCredential::GetStringValue(DWORD id, LPWSTR* ppsz)
{
    if (!ppsz) return E_INVALIDARG;
    *ppsz = nullptr;
    try
    {
        switch (id)
        {
        case AFI_LABEL: return SHStrDupW(L"AuraSense", ppsz);
        case AFI_STATUS: return SHStrDupW(StatusText().c_str(), ppsz);
        case AFI_TILEIMAGE:
        case AFI_SUBMIT: return SHStrDupW(kFields[id].pszLabel, ppsz);
        default: return E_INVALIDARG;
        }
    }
    catch (...) { return E_OUTOFMEMORY; }
}

IFACEMETHODIMP AuraCredential::GetBitmapValue(DWORD id, HBITMAP* phbmp)
{
    if (id != AFI_TILEIMAGE || !phbmp) return E_INVALIDARG;
    *phbmp = static_cast<HBITMAP>(LoadImageW(g_hinst, MAKEINTRESOURCEW(IDB_TILE_IMAGE), IMAGE_BITMAP, 0, 0, LR_CREATEDIBSECTION));
    return *phbmp ? S_OK : HRESULT_FROM_WIN32(GetLastError());
}

IFACEMETHODIMP AuraCredential::GetSubmitButtonValue(DWORD id, DWORD* pdwAdjacentTo)
{
    if (id != AFI_SUBMIT || !pdwAdjacentTo) return E_INVALIDARG;
    *pdwAdjacentTo = AFI_STATUS;
    return S_OK;
}

IFACEMETHODIMP AuraCredential::GetCheckboxValue(DWORD, BOOL*, LPWSTR*) { return E_NOTIMPL; }
IFACEMETHODIMP AuraCredential::GetComboBoxValueCount(DWORD, DWORD*, DWORD*) { return E_NOTIMPL; }
IFACEMETHODIMP AuraCredential::GetComboBoxValueAt(DWORD, DWORD, LPWSTR*) { return E_NOTIMPL; }
IFACEMETHODIMP AuraCredential::SetStringValue(DWORD, LPCWSTR) { return E_NOTIMPL; }
IFACEMETHODIMP AuraCredential::SetCheckboxValue(DWORD, BOOL) { return E_NOTIMPL; }
IFACEMETHODIMP AuraCredential::SetComboBoxSelectedValue(DWORD, DWORD) { return E_NOTIMPL; }
IFACEMETHODIMP AuraCredential::CommandLinkClicked(DWORD) { return E_NOTIMPL; }

IFACEMETHODIMP AuraCredential::GetSerialization(CREDENTIAL_PROVIDER_GET_SERIALIZATION_RESPONSE* pcpgsr,
                                                CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* pcpcs,
                                                LPWSTR* ppszOptionalStatusText,
                                                CREDENTIAL_PROVIDER_STATUS_ICON* pcpsiOptionalStatusIcon)
{
    if (!pcpgsr || !pcpcs) return E_INVALIDARG;
    *pcpgsr = CPGSR_NO_CREDENTIAL_NOT_FINISHED;
    if (ppszOptionalStatusText) *ppszOptionalStatusText = nullptr;
    if (pcpsiOptionalStatusIcon) *pcpsiOptionalStatusIcon = CPSI_NONE;
    ZeroMemory(pcpcs, sizeof(*pcpcs));

    try
    {
        std::wstring requestId, password, error;
        // 1. An unlock AuraSense already decided on (proximity, phone, Continuity).
        bool have = _link && _link->TakeAutoUnlock(_state.sid, requestId, password);
        // 2. Otherwise the user pressed Unlock: ask the service, which checks the device is nearby.
        if (!have && _link) have = _link->Pull(_state.sid, 4000, requestId, password, error);
        if (!have)
        {
            if (ppszOptionalStatusText) SHStrDupW(error.empty() ? L"AuraSense couldn't unlock this PC." : error.c_str(), ppszOptionalStatusText);
            if (pcpsiOptionalStatusIcon) *pcpsiOptionalStatusIcon = CPSI_WARNING;
            return S_OK;
        }

        std::wstring qualified = _qualifiedName.empty() ? QualifiedNameFromSid(_state.sid) : _qualifiedName;
        HRESULT hr = BuildUnlockSerialization(_cpus, qualified, password, pcpcs);
        SecureZeroString(password);
        if (FAILED(hr))
        {
            AuraLog(L"Could not build the unlock request (0x%08lX)", static_cast<unsigned long>(hr));
            _link->ReportResult(requestId, static_cast<NTSTATUS>(0xC0000001L), 0);
            return hr;
        }
        _lastRequest = requestId;
        *pcpgsr = CPGSR_RETURN_CREDENTIAL_FINISHED;
        AuraLog(L"Submitted an AuraSense unlock");
        return S_OK;
    }
    catch (...)
    {
        return E_FAIL;
    }
}

IFACEMETHODIMP AuraCredential::ReportResult(NTSTATUS ntsStatus, NTSTATUS ntsSubstatus, LPWSTR* ppszOptionalStatusText,
                                            CREDENTIAL_PROVIDER_STATUS_ICON* pcpsiOptionalStatusIcon)
{
    if (ppszOptionalStatusText) *ppszOptionalStatusText = nullptr;
    if (pcpsiOptionalStatusIcon) *pcpsiOptionalStatusIcon = CPSI_NONE;
    if (_link && !_lastRequest.empty()) _link->ReportResult(_lastRequest, ntsStatus, ntsSubstatus);
    if (ntsStatus != 0)
    {
        AuraLog(L"Windows refused the unlock: 0x%08lX / 0x%08lX", static_cast<unsigned long>(ntsStatus), static_cast<unsigned long>(ntsSubstatus));
        if (ppszOptionalStatusText)
            SHStrDupW(L"Windows rejected the password saved in AuraSense. Sign in with your PIN or password, then update it in AuraSense.", ppszOptionalStatusText);
        if (pcpsiOptionalStatusIcon) *pcpsiOptionalStatusIcon = CPSI_ERROR;
    }
    _lastRequest.clear();
    return S_OK;
}

IFACEMETHODIMP AuraCredential::GetUserSid(LPWSTR* ppszSid)
{
    if (!ppszSid) return E_INVALIDARG;
    return SHStrDupW(_state.sid.c_str(), ppszSid);
}

// MARK: - Provider

AuraProvider::AuraProvider() { DllAddRef(); }

AuraProvider::~AuraProvider()
{
    ReleaseCredentials();
    if (_link) _link->Stop();
    _link.reset();
    if (_userArray) _userArray->Release();
    DllRelease();
}

IFACEMETHODIMP_(ULONG) AuraProvider::AddRef() { return InterlockedIncrement(&_ref); }

IFACEMETHODIMP_(ULONG) AuraProvider::Release()
{
    LONG r = InterlockedDecrement(&_ref);
    if (r == 0) delete this;
    return r;
}

IFACEMETHODIMP AuraProvider::QueryInterface(REFIID riid, void** ppv)
{
    if (!ppv) return E_INVALIDARG;
    *ppv = nullptr;
    if (riid == IID_IUnknown || riid == IID_ICredentialProvider)
        *ppv = static_cast<ICredentialProvider*>(this);
    else if (riid == IID_ICredentialProviderSetUserArray)
        *ppv = static_cast<ICredentialProviderSetUserArray*>(this);
    else
        return E_NOINTERFACE;
    AddRef();
    return S_OK;
}

// AuraSense only unlocks a signed-in, locked session (like the macOS lock screen fill).
// The boot/sign-out sign-in screen and CredUI prompts keep Windows' own providers.
IFACEMETHODIMP AuraProvider::SetUsageScenario(CREDENTIAL_PROVIDER_USAGE_SCENARIO cpus, DWORD)
{
    _cpus = cpus;
    if (cpus != CPUS_UNLOCK_WORKSTATION)
    {
        _supported = false;
        return E_NOTIMPL;
    }
    _supported = true;
    if (!_link) _link = ServiceLink::Start(L"unlock");
    return S_OK;
}

IFACEMETHODIMP AuraProvider::SetSerialization(const CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION*) { return E_NOTIMPL; }

IFACEMETHODIMP AuraProvider::Advise(ICredentialProviderEvents* pcpe, UINT_PTR ctx)
{
    if (_link) _link->SetEvents(pcpe, ctx);
    return S_OK;
}

IFACEMETHODIMP AuraProvider::UnAdvise()
{
    if (_link) _link->SetEvents(nullptr, 0);
    return S_OK;
}

IFACEMETHODIMP AuraProvider::GetFieldDescriptorCount(DWORD* pdwCount)
{
    if (!pdwCount) return E_INVALIDARG;
    *pdwCount = AFI_NUM_FIELDS;
    return S_OK;
}

IFACEMETHODIMP AuraProvider::GetFieldDescriptorAt(DWORD dwIndex, CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR** ppcpfd)
{
    if (!ppcpfd) return E_INVALIDARG;
    *ppcpfd = nullptr;
    if (dwIndex >= AFI_NUM_FIELDS) return E_INVALIDARG;
    return FieldDescriptorCoAllocCopy(kFields[dwIndex], ppcpfd);
}

IFACEMETHODIMP AuraProvider::SetUserArray(ICredentialProviderUserArray* users)
{
    if (_userArray) _userArray->Release();
    _userArray = users;
    if (_userArray) _userArray->AddRef();
    return S_OK;
}

void AuraProvider::ReleaseCredentials()
{
    for (auto* c : _credentials) c->Release();
    _credentials.clear();
}

// One tile per locked user who has a password saved in AuraSense.
void AuraProvider::RebuildCredentials()
{
    ReleaseCredentials();
    if (!_supported || !_link) return;
    auto states = _link->Users();

    struct Candidate { std::wstring sid; std::wstring qualified; };
    std::vector<Candidate> candidates;
    if (_userArray)
    {
        DWORD count = 0;
        if (SUCCEEDED(_userArray->GetCount(&count)))
        {
            for (DWORD i = 0; i < count; i++)
            {
                ICredentialProviderUser* user = nullptr;
                if (FAILED(_userArray->GetAt(i, &user)) || !user) continue;
                LPWSTR sid = nullptr;
                LPWSTR qualified = nullptr;
                if (SUCCEEDED(user->GetSid(&sid)) && sid)
                {
                    Candidate c;
                    c.sid = sid;
                    if (SUCCEEDED(user->GetStringValue(kPKEY_QualifiedUserName, &qualified)) && qualified)
                    {
                        c.qualified = qualified;
                        CoTaskMemFree(qualified);
                    }
                    candidates.push_back(c);
                    CoTaskMemFree(sid);
                }
                user->Release();
            }
        }
    }

    for (const auto& s : states)
    {
        if (!s.hasSecret) continue;
        std::wstring qualified;
        bool inArray = candidates.empty();
        for (const auto& c : candidates)
        {
            if (_wcsicmp(c.sid.c_str(), s.sid.c_str()) == 0)
            {
                inArray = true;
                qualified = c.qualified;
            }
        }
        if (!inArray) continue;
        auto* cred = new (std::nothrow) AuraCredential(this, _link, _cpus, s, qualified);
        if (cred) _credentials.push_back(cred);
    }
}

IFACEMETHODIMP AuraProvider::GetCredentialCount(DWORD* pdwCount, DWORD* pdwDefault, BOOL* pbAutoLogonWithDefault)
{
    if (!pdwCount || !pdwDefault || !pbAutoLogonWithDefault) return E_INVALIDARG;
    *pdwCount = 0;
    *pdwDefault = CREDENTIAL_PROVIDER_NO_DEFAULT;
    *pbAutoLogonWithDefault = FALSE;
    try
    {
        RebuildCredentials();
        *pdwCount = static_cast<DWORD>(_credentials.size());

        // A pending AuraSense unlock makes that user's tile the default and submits it right away.
        std::wstring sid;
        if (_link && _link->PeekAutoUnlock(sid))
        {
            for (DWORD i = 0; i < _credentials.size(); i++)
            {
                if (_wcsicmp(_credentials[i]->Sid().c_str(), sid.c_str()) == 0)
                {
                    *pdwDefault = i;
                    *pbAutoLogonWithDefault = TRUE;
                    AuraLog(L"Auto-submitting an AuraSense unlock");
                    break;
                }
            }
        }
        return S_OK;
    }
    catch (...)
    {
        ReleaseCredentials();
        *pdwCount = 0;
        return S_OK;
    }
}

IFACEMETHODIMP AuraProvider::GetCredentialAt(DWORD dwIndex, ICredentialProviderCredential** ppcpc)
{
    if (!ppcpc) return E_INVALIDARG;
    *ppcpc = nullptr;
    if (dwIndex >= _credentials.size()) return E_INVALIDARG;
    return _credentials[dwIndex]->QueryInterface(IID_ICredentialProviderCredential, reinterpret_cast<void**>(ppcpc));
}

HRESULT AuraProvider_CreateInstance(REFIID riid, void** ppv)
{
    auto* p = new (std::nothrow) AuraProvider();
    if (!p) return E_OUTOFMEMORY;
    HRESULT hr = p->QueryInterface(riid, ppv);
    p->Release();
    return hr;
}

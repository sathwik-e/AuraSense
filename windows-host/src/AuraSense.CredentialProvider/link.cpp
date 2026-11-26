#include "link.h"
#include <cstring>

static const wchar_t* kPipeName = L"\\\\.\\pipe\\AuraSense.Logon";
static const size_t kMaxLine = 64 * 1024;

struct SrwExclusive
{
    explicit SrwExclusive(SRWLOCK* l) : lock(l) { AcquireSRWLockExclusive(lock); }
    ~SrwExclusive() { ReleaseSRWLockExclusive(lock); }
    SRWLOCK* lock;
};

std::shared_ptr<ServiceLink> ServiceLink::Start(const wchar_t* scenario)
{
    std::shared_ptr<ServiceLink> link(new ServiceLink());
    link->_scenario = scenario;
    ProcessIdToSessionId(GetCurrentProcessId(), &link->_session);
    link->_stop = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!link->_stop) return nullptr;
    link->_self = link;
    DllAddRef();
    link->_thread = CreateThread(nullptr, 0, ThreadProc, link.get(), 0, nullptr);
    if (!link->_thread)
    {
        link->_self.reset();
        DllRelease();
        return nullptr;
    }
    return link;
}

ServiceLink::~ServiceLink()
{
    for (auto& kv : _pending)
    {
        SecureZeroString(kv.second.password);
        if (kv.second.event) CloseHandle(kv.second.event);
    }
    if (_stop) CloseHandle(_stop);
    if (_thread) CloseHandle(_thread);
}

void ServiceLink::Stop()
{
    if (_stop) SetEvent(_stop);
    {
        SrwExclusive g(&_lock);
        if (_events) _events->Release();
        _events = nullptr;
        if (_pipe != INVALID_HANDLE_VALUE) CancelIoEx(_pipe, nullptr);
    }
    // Wait briefly; never block LogonUI for long. The thread holds its own reference to us.
    if (_thread && GetCurrentThreadId() != GetThreadId(_thread)) WaitForSingleObject(_thread, 1500);
}

void ServiceLink::SetEvents(ICredentialProviderEvents* events, UINT_PTR context)
{
    SrwExclusive g(&_lock);
    if (_events) _events->Release();
    _events = events;
    _context = context;
    if (_events) _events->AddRef();
}

std::vector<AuraUserState> ServiceLink::Users()
{
    SrwExclusive g(&_lock);
    return _users;
}

bool ServiceLink::PeekAutoUnlock(std::wstring& sid)
{
    SrwExclusive g(&_lock);
    ULONGLONG now = GetTickCount64();
    for (auto& kv : _pending)
    {
        if (!kv.second.isPull && kv.second.expires > now && !kv.second.password.empty())
        {
            sid = kv.second.sid;
            return true;
        }
    }
    return false;
}

bool ServiceLink::TakeAutoUnlock(const std::wstring& sid, std::wstring& requestId, std::wstring& password)
{
    SrwExclusive g(&_lock);
    ULONGLONG now = GetTickCount64();
    for (auto it = _pending.begin(); it != _pending.end(); ++it)
    {
        if (!it->second.isPull && it->second.sid == sid && it->second.expires > now && !it->second.password.empty())
        {
            requestId = it->first;
            password = it->second.password;
            SecureZeroString(it->second.password);
            _pending.erase(it);
            return true;
        }
    }
    return false;
}

bool ServiceLink::Pull(const std::wstring& sid, DWORD timeoutMs, std::wstring& requestId, std::wstring& password, std::wstring& error)
{
    wchar_t id[32];
    _snwprintf(id, ARRAYSIZE(id), L"c%ld-%lu", InterlockedIncrement(&_pullCounter), GetTickCount());
    requestId = id;
    HANDLE ev = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!ev) return false;
    {
        SrwExclusive g(&_lock);
        Pending p;
        p.sid = sid;
        p.isPull = true;
        p.event = ev;
        p.expires = GetTickCount64() + timeoutMs + 1000;
        _pending[requestId] = p;
    }
    bool sent = WriteLine("PULL " + WideToUtf8(requestId) + " " + WideToUtf8(sid));
    DWORD wait = sent ? WaitForSingleObject(ev, timeoutMs) : WAIT_FAILED;

    bool ok = false;
    {
        SrwExclusive g(&_lock);
        auto it = _pending.find(requestId);
        if (it != _pending.end())
        {
            if (wait == WAIT_OBJECT_0 && it->second.answered)
            {
                if (!it->second.password.empty())
                {
                    password = it->second.password;
                    ok = true;
                }
                else
                {
                    error = it->second.error;
                }
            }
            SecureZeroString(it->second.password);
            _pending.erase(it);
        }
    }
    CloseHandle(ev);
    if (!ok && error.empty())
        error = sent ? L"AuraSense didn't answer in time. Use your PIN or password." : L"AuraSense isn't running. Use your PIN or password.";
    return ok;
}

void ServiceLink::ReportResult(const std::wstring& requestId, NTSTATUS status, NTSTATUS subStatus)
{
    if (requestId.empty()) return;
    char buf[64];
    snprintf(buf, sizeof(buf), " %08lX %08lX", static_cast<unsigned long>(status), static_cast<unsigned long>(subStatus));
    WriteLine("RESULT " + WideToUtf8(requestId) + buf);
}

DWORD WINAPI ServiceLink::ThreadProc(LPVOID param)
{
    auto* self = static_cast<ServiceLink*>(param);
    std::shared_ptr<ServiceLink> keep = self->_self;
    self->_self.reset();
    self->Run();
    keep.reset();
    DllRelease();
    return 0;
}

void ServiceLink::Run()
{
    while (WaitForSingleObject(_stop, 0) != WAIT_OBJECT_0)
    {
        if (Connect())
        {
            ReadLoop();
            {
                SrwExclusive g(&_lock);
                if (_pipe != INVALID_HANDLE_VALUE) CloseHandle(_pipe);
                _pipe = INVALID_HANDLE_VALUE;
                _users.clear();
                _staging.clear();
                _lastSignature.clear();
            }
            NotifyChanged();
        }
        if (WaitForSingleObject(_stop, 2000) == WAIT_OBJECT_0) break;
    }
}

bool ServiceLink::Connect()
{
    HANDLE h = CreateFileW(kPipeName, GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
                           FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr);
    if (h == INVALID_HANDLE_VALUE)
    {
        if (GetLastError() == ERROR_PIPE_BUSY) WaitNamedPipeW(kPipeName, 1000);
        return false;
    }
    DWORD mode = PIPE_READMODE_BYTE;
    SetNamedPipeHandleState(h, &mode, nullptr, nullptr);
    if (!VerifyServer(h))
    {
        AuraLog(L"Refusing a pipe server that is not the AuraSense service");
        CloseHandle(h);
        return false;
    }
    {
        SrwExclusive g(&_lock);
        _pipe = h;
    }
    char hello[96];
    snprintf(hello, sizeof(hello), "HELLO %lu %s 1", static_cast<unsigned long>(_session), WideToUtf8(_scenario).c_str());
    if (!WriteLine(hello)) return false;
    AuraLog(L"Connected to the AuraSense service (session %lu)", _session);
    return true;
}

// The server must be a session-0 process named AuraSense.Service.exe (the service, running as SYSTEM).
bool ServiceLink::VerifyServer(HANDLE pipe)
{
    ULONG serverPid = 0;
    if (!GetNamedPipeServerProcessId(pipe, &serverPid)) return false;
    DWORD serverSession = 1;
    if (!ProcessIdToSessionId(serverPid, &serverSession) || serverSession != 0) return false;
    HANDLE proc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, serverPid);
    if (!proc) return false;
    wchar_t path[MAX_PATH * 2];
    DWORD size = ARRAYSIZE(path);
    bool ok = false;
    if (QueryFullProcessImageNameW(proc, 0, path, &size))
    {
        const wchar_t* name = wcsrchr(path, L'\\');
        ok = name && _wcsicmp(name + 1, L"AuraSense.Service.exe") == 0;
    }
    CloseHandle(proc);
    return ok;
}

void ServiceLink::ReadLoop()
{
    OVERLAPPED ov = {};
    ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!ov.hEvent) return;
    std::string pending;
    char buf[4096];
    for (;;)
    {
        ResetEvent(ov.hEvent);
        DWORD read = 0;
        HANDLE pipe;
        {
            SrwExclusive g(&_lock);
            pipe = _pipe;
        }
        if (pipe == INVALID_HANDLE_VALUE) break;
        BOOL ok = ReadFile(pipe, buf, sizeof(buf), &read, &ov);
        if (!ok)
        {
            if (GetLastError() != ERROR_IO_PENDING) break;
            HANDLE waits[2] = {ov.hEvent, _stop};
            DWORD w = WaitForMultipleObjects(2, waits, FALSE, INFINITE);
            if (w != WAIT_OBJECT_0)
            {
                CancelIoEx(pipe, &ov);
                GetOverlappedResult(pipe, &ov, &read, TRUE);
                break;
            }
            if (!GetOverlappedResult(pipe, &ov, &read, FALSE)) break;
        }
        if (read == 0) break;
        pending.append(buf, read);
        size_t nl;
        while ((nl = pending.find('\n')) != std::string::npos)
        {
            std::string line = pending.substr(0, nl);
            pending.erase(0, nl + 1);
            if (!line.empty() && line.back() == '\r') line.pop_back();
            HandleLine(line);
            SecureZeroMemory(&line[0], line.size());
        }
        if (pending.size() > kMaxLine) break;
    }
    if (!pending.empty()) SecureZeroMemory(&pending[0], pending.size());
    CloseHandle(ov.hEvent);
}

static std::vector<std::string> Split(const std::string& s)
{
    std::vector<std::string> parts;
    size_t start = 0;
    while (start <= s.size())
    {
        size_t sp = s.find(' ', start);
        if (sp == std::string::npos) sp = s.size();
        parts.push_back(s.substr(start, sp - start));
        start = sp + 1;
    }
    return parts;
}

std::string ServiceLink::Signature()
{
    std::string sig;
    for (auto& u : _users)
        sig += WideToUtf8(u.sid) + (u.hasSecret ? "1" : "0") + (u.present ? "1" : "0") + WideToUtf8(u.deviceName) + "|";
    return sig;
}

void ServiceLink::HandleLine(const std::string& line)
{
    auto p = Split(line);
    if (p.empty()) return;
    bool notify = false;
    bool wake = false;

    if (p[0] == "RESET")
    {
        SrwExclusive g(&_lock);
        _staging.clear();
    }
    else if (p[0] == "USER" && p.size() >= 5)
    {
        std::vector<BYTE> dev;
        Base64Decode(p[4], dev);
        AuraUserState u;
        u.sid = Utf8ToWide(p[1]);
        u.hasSecret = p[2] == "1";
        u.present = p[3] == "1";
        u.deviceName = Utf8ToWide(std::string(dev.begin(), dev.end()));
        SrwExclusive g(&_lock);
        _staging.push_back(u);
    }
    else if (p[0] == "END")
    {
        // Swap in the whole snapshot at once so LogonUI never enumerates a half-received state.
        SrwExclusive g(&_lock);
        _users = _staging;
        _staging.clear();
        std::string sig = Signature();
        if (sig != _lastSignature)
        {
            _lastSignature = sig;
            notify = true;
        }
    }
    else if (p[0] == "UNLOCK" && p.size() >= 4)
    {
        std::vector<BYTE> raw;
        if (!Base64Decode(p[3], raw) || raw.size() < 2 || raw.size() % 2 != 0) return;
        std::wstring password(reinterpret_cast<const wchar_t*>(raw.data()), raw.size() / 2);
        SecureZeroMemory(raw.data(), raw.size());
        std::wstring id = Utf8ToWide(p[1]);
        SrwExclusive g(&_lock);
        auto it = _pending.find(id);
        if (it != _pending.end() && it->second.isPull)
        {
            it->second.password = password;
            it->second.answered = true;
            SetEvent(it->second.event);
        }
        else
        {
            Pending pend;
            pend.sid = Utf8ToWide(p[2]);
            pend.password = password;
            pend.expires = GetTickCount64() + 15000;
            _pending[id] = pend;
            notify = true;
            wake = true;
        }
        SecureZeroString(password);
    }
    else if (p[0] == "DENY" && p.size() >= 3)
    {
        std::vector<BYTE> msg;
        Base64Decode(p[2], msg);
        std::wstring id = Utf8ToWide(p[1]);
        SrwExclusive g(&_lock);
        auto it = _pending.find(id);
        if (it != _pending.end() && it->second.isPull)
        {
            it->second.error = Utf8ToWide(std::string(msg.begin(), msg.end()));
            it->second.answered = true;
            SetEvent(it->second.event);
        }
    }

    if (wake) WakeDisplay();
    if (notify) NotifyChanged();
}

bool ServiceLink::WriteLine(const std::string& line)
{
    HANDLE pipe;
    {
        SrwExclusive g(&_lock);
        pipe = _pipe;
    }
    if (pipe == INVALID_HANDLE_VALUE) return false;
    SrwExclusive w(&_writeLock);
    std::string data = line + "\n";
    OVERLAPPED ov = {};
    ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!ov.hEvent) return false;
    DWORD written = 0;
    BOOL ok = WriteFile(pipe, data.data(), static_cast<DWORD>(data.size()), &written, &ov);
    if (!ok && GetLastError() == ERROR_IO_PENDING)
    {
        if (WaitForSingleObject(ov.hEvent, 3000) == WAIT_OBJECT_0)
            ok = GetOverlappedResult(pipe, &ov, &written, FALSE);
        else
        {
            CancelIoEx(pipe, &ov);
            GetOverlappedResult(pipe, &ov, &written, TRUE);
            ok = FALSE;
        }
    }
    CloseHandle(ov.hEvent);
    return ok && written == data.size();
}

void ServiceLink::NotifyChanged()
{
    ICredentialProviderEvents* events = nullptr;
    UINT_PTR ctx = 0;
    {
        SrwExclusive g(&_lock);
        events = _events;
        ctx = _context;
        if (events) events->AddRef();
    }
    if (events)
    {
        events->CredentialsChanged(ctx);
        events->Release();
    }
}

// Wakes sleeping monitors (internal and external) so the unlock is visible. LogonUI runs on the
// secure desktop, where input injection is allowed for this process.
void ServiceLink::WakeDisplay()
{
    SetThreadExecutionState(ES_DISPLAY_REQUIRED);
    INPUT inputs[2] = {};
    inputs[0].type = INPUT_MOUSE;
    inputs[0].mi.dx = 1;
    inputs[0].mi.dwFlags = MOUSEEVENTF_MOVE;
    inputs[1].type = INPUT_MOUSE;
    inputs[1].mi.dx = -1;
    inputs[1].mi.dwFlags = MOUSEEVENTF_MOVE;
    SendInput(2, inputs, sizeof(INPUT));
}

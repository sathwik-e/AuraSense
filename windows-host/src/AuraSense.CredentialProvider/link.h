// Connection from the credential provider (inside LogonUI) to the AuraSense service.
#pragma once
#include "common.h"
#include <map>
#include <memory>

class ServiceLink : public std::enable_shared_from_this<ServiceLink>
{
public:
    static std::shared_ptr<ServiceLink> Start(const wchar_t* scenario);
    ~ServiceLink();

    // Stops the worker thread. Safe to call more than once.
    void Stop();

    // LogonUI's event sink, used to ask for re-enumeration when the service changes something.
    void SetEvents(ICredentialProviderEvents* events, UINT_PTR context);

    std::vector<AuraUserState> Users();

    // A service-initiated unlock (proximity / phone) waiting to be submitted for this user.
    bool PeekAutoUnlock(std::wstring& sid);
    bool TakeAutoUnlock(const std::wstring& sid, std::wstring& requestId, std::wstring& password);

    // The user pressed the tile: ask the service, wait up to timeoutMs for credentials or a refusal.
    bool Pull(const std::wstring& sid, DWORD timeoutMs, std::wstring& requestId, std::wstring& password, std::wstring& error);

    void ReportResult(const std::wstring& requestId, NTSTATUS status, NTSTATUS subStatus);

private:
    ServiceLink() = default;
    static DWORD WINAPI ThreadProc(LPVOID param);
    void Run();
    bool Connect();
    bool VerifyServer(HANDLE pipe);
    void ReadLoop();
    void HandleLine(const std::string& line);
    bool WriteLine(const std::string& line);
    void NotifyChanged();
    void WakeDisplay();
    std::string Signature();

    struct Pending
    {
        std::wstring sid;
        std::wstring password;
        std::wstring error;
        ULONGLONG expires = 0;
        bool isPull = false;
        bool answered = false;
        HANDLE event = nullptr;
    };

    SRWLOCK _lock = SRWLOCK_INIT;
    SRWLOCK _writeLock = SRWLOCK_INIT;
    HANDLE _stop = nullptr;
    HANDLE _thread = nullptr;
    HANDLE _pipe = INVALID_HANDLE_VALUE;
    std::wstring _scenario;
    DWORD _session = 0;
    std::vector<AuraUserState> _users;
    std::vector<AuraUserState> _staging; // snapshot being received (RESET … END)
    std::map<std::wstring, Pending> _pending;
    std::string _lastSignature;
    ICredentialProviderEvents* _events = nullptr;
    UINT_PTR _context = 0;
    LONG _pullCounter = 0;
    std::shared_ptr<ServiceLink> _self; // keeps the object alive while the thread runs
};

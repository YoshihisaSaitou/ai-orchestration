#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <objbase.h>
#include <cstdio>
#include <string>

// The lock is only a hint for skipping speculative work. Desktop remains the
// authority on discovery and Host must still acquire its exclusive writer lock.
static bool writerPresent()
{
    wchar_t data[32768];
    DWORD n = GetEnvironmentVariableW(L"LOCALAPPDATA", data, ARRAYSIZE(data));
    if (!n || n >= ARRAYSIZE(data)) return true;
    auto path = std::wstring(data) + L"\\AiOrchestration\\host.lock";
    HANDLE file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE |
        FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return GetLastError() == ERROR_SHARING_VIOLATION;
    CloseHandle(file);
    return false;
}

static HANDLE spawn(const std::wstring& directory, const wchar_t* name,
                    const std::wstring& id, DWORD flags)
{
    auto exe = directory + L"\\" + name;
    auto command = L"\"" + exe + L"\"";
    if (!id.empty())
    {
        command += L" --parallel-start " + id;
        flags |= ABOVE_NORMAL_PRIORITY_CLASS;
    }
    STARTUPINFOW si{};
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi{};
    if (!CreateProcessW(exe.c_str(), command.data(), nullptr, nullptr, FALSE,
                        flags, nullptr, directory.c_str(), &si, &pi))
        return nullptr;
    CloseHandle(pi.hThread);
    return pi.hProcess;
}

static unsigned long long ticks(FILETIME time)
{
    return (static_cast<unsigned long long>(time.dwHighDateTime) << 32) | time.dwLowDateTime;
}

// Debug measurement includes the native entry point and both child processes.
static void report(HANDLE desktop, HANDLE connected)
{
    HANDLE handles[] = { connected, desktop };
    DWORD status = WaitForMultipleObjects(2, handles, FALSE, 45000);
    FILETIME now, start, exitTime, kernel, user;
    GetSystemTimePreciseAsFileTime(&now);
    if (status != WAIT_OBJECT_0 ||
        !GetProcessTimes(GetCurrentProcess(), &start, &exitTime, &kernel, &user)) return;
    char line[120];
    int length = sprintf_s(line, "desktop_pid=%lu launch_connected_ms=%llu\r\n",
        GetProcessId(desktop), (ticks(now) - ticks(start)) / 10000);
    DWORD written;
    WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), line, static_cast<DWORD>(length), &written, nullptr);
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int)
{
    wchar_t path[32768];
    DWORD n = GetModuleFileNameW(nullptr, path, ARRAYSIZE(path));
    if (!n || n >= ARRAYSIZE(path)) return 1;
    std::wstring root(path, n);
    root.resize(root.find_last_of(L'\\'));
    GUID guid;
    wchar_t key[39];
    HANDLE host = nullptr;
    std::wstring id;
    if (!writerPresent() && SUCCEEDED(CoCreateGuid(&guid)) && StringFromGUID2(guid, key, ARRAYSIZE(key)))
    {
        CharLowerBuffW(key, 38);
        host = spawn(root + L"\\Host", L"AiOrchestration.Host.exe", key, CREATE_NO_WINDOW);
        if (host) id = key;
    }

    wchar_t timing[2];
    HANDLE connected = nullptr;
    if (host && GetEnvironmentVariableW(L"AO_STARTUP_TIMING", timing, 2) == 1 && timing[0] == L'1')
        connected = CreateEventW(nullptr, TRUE, FALSE, (L"Local\\AiOrchestration-" + id + L"-connected").c_str());

    HANDLE desktop = spawn(root, L"AiOrchestration.Desktop.exe", id, 0);
    if (!desktop)
    {
        if (host)
        {
            auto cancel = CreateEventW(nullptr, TRUE, FALSE, (L"Local\\AiOrchestration-" + id + L"-cancel").c_str());
            if (cancel)
            {
                SetEvent(cancel);
                WaitForSingleObject(host, 3000);
                CloseHandle(cancel);
            }
        }
        MessageBoxW(nullptr, L"Desktop \u3092\u8d77\u52d5\u3067\u304d\u307e\u305b\u3093\u3002",
                    L"AI Orchestration", MB_ICONERROR);
    }
    if (connected && desktop) report(desktop, connected);
    if (desktop) CloseHandle(desktop);
    if (connected) CloseHandle(connected);
    if (host) CloseHandle(host);
    return desktop ? 0 : 1;
}

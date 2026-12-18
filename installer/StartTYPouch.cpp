#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>
#include <userenv.h>
#include <memory>
#include <string>
#include <string_view>
#include <vector>

namespace {
struct CloseHandleOnExit {
    void operator()(HANDLE handle) const { CloseHandle(handle); }
};
using Handle = std::unique_ptr<void, CloseHandleOnExit>;

std::vector<BYTE> ReadToken(HANDLE token, TOKEN_INFORMATION_CLASS type)
{
    DWORD size = 0;
    if (GetTokenInformation(token, type, nullptr, 0, &size) || GetLastError() != ERROR_INSUFFICIENT_BUFFER)
        return {};
    std::vector<BYTE> value(size);
    if (!GetTokenInformation(token, type, value.data(), size, &size)) return {};
    return value;
}

int Failure(unsigned stage, DWORD error)
{
    return static_cast<int>((stage << 16) | (error & 0xffff));
}

int StartTYPouch(const std::wstring& directory)
{
    const HWND desktop = GetShellWindow();
    DWORD pid = 0, shellSession = 0, setupSession = 0;
    if (!desktop || !GetWindowThreadProcessId(desktop, &pid) ||
        !ProcessIdToSessionId(pid, &shellSession) || !ProcessIdToSessionId(GetCurrentProcessId(), &setupSession) ||
        shellSession == 0 || shellSession != setupSession)
        return Failure(1, ERROR_NO_SUCH_LOGON_SESSION);

    const Handle shell(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid));
    if (!shell) return Failure(2, GetLastError());
    HANDLE rawToken = nullptr;
    if (!OpenProcessToken(shell.get(), TOKEN_QUERY | TOKEN_DUPLICATE, &rawToken)) return Failure(2, GetLastError());
    const Handle shellToken(rawToken);
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &rawToken)) return Failure(2, GetLastError());
    const Handle setupToken(rawToken);

    // Launch only in the same account's ordinary desktop session.
    const auto shellUser = ReadToken(shellToken.get(), TokenUser);
    const auto setupUser = ReadToken(setupToken.get(), TokenUser);
    const auto shellIntegrity = ReadToken(shellToken.get(), TokenIntegrityLevel);
    if (shellUser.empty() || setupUser.empty() || shellIntegrity.empty() ||
        !EqualSid(reinterpret_cast<const TOKEN_USER*>(shellUser.data())->User.Sid,
            reinterpret_cast<const TOKEN_USER*>(setupUser.data())->User.Sid))
        return Failure(3, ERROR_ACCESS_DENIED);
    const PSID integrity = reinterpret_cast<const TOKEN_MANDATORY_LABEL*>(shellIntegrity.data())->Label.Sid;
    if (!IsValidSid(integrity) || !*GetSidSubAuthorityCount(integrity)) return Failure(3, ERROR_INVALID_SID);
    const DWORD level = *GetSidSubAuthority(integrity, *GetSidSubAuthorityCount(integrity) - 1);
    if (level < SECURITY_MANDATORY_MEDIUM_RID || level >= SECURITY_MANDATORY_HIGH_RID)
        return Failure(3, ERROR_ACCESS_DENIED);

    if (!DuplicateTokenEx(shellToken.get(), TOKEN_QUERY | TOKEN_DUPLICATE | TOKEN_ASSIGN_PRIMARY,
        nullptr, SecurityImpersonation, TokenPrimary, &rawToken))
        return Failure(4, GetLastError());
    const Handle primary(rawToken);
    void* environment = nullptr;
    if (!CreateEnvironmentBlock(&environment, primary.get(), FALSE)) return Failure(4, GetLastError());

    const std::wstring executable = directory + L"\\TYPouch.exe";
    std::wstring command = L"\"" + executable + L"\" --after-install";
    STARTUPINFOW startup{};
    startup.cb = sizeof(startup);
    PROCESS_INFORMATION process{};
    // The verified shell and Setup already share a session. Let Windows inherit the desktop.
    BOOL launched = CreateProcessAsUserW(primary.get(), executable.c_str(), command.data(), nullptr, nullptr,
        FALSE, CREATE_UNICODE_ENVIRONMENT, environment, directory.c_str(), &startup, &process);
    if (!launched)
    {
        const DWORD firstError = GetLastError();
        if (firstError == ERROR_ACCESS_DENIED || firstError == ERROR_PRIVILEGE_NOT_HELD)
        {
            command = L"\"" + executable + L"\" --after-install";
            launched = CreateProcessWithTokenW(primary.get(), 0, executable.c_str(), command.data(),
                CREATE_UNICODE_ENVIRONMENT, environment, directory.c_str(), &startup, &process);
        }
        else
        {
            DestroyEnvironmentBlock(environment);
            return Failure(7, firstError);
        }
    }
    const DWORD launchError = launched ? ERROR_SUCCESS : GetLastError();
    DestroyEnvironmentBlock(environment);
    if (!launched) return Failure(5, launchError);
    const Handle child(process.hProcess), thread(process.hThread);
    const DWORD wait = WaitForSingleObject(child.get(), 1500);
    if (wait == WAIT_TIMEOUT) return 0;
    if (wait == WAIT_FAILED) return Failure(6, GetLastError());
    DWORD exitCode = 0;
    if (!GetExitCodeProcess(child.get(), &exitCode)) return Failure(6, GetLastError());
    return Failure(6, exitCode);
}
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int)
{
    int count = 0;
    LPWSTR* arguments = CommandLineToArgvW(GetCommandLineW(), &count);
    if (!arguments) return Failure(1, GetLastError());
    const bool reportFailure = count == 3 && std::wstring_view(arguments[2]) == L"--report-failure";
    const std::wstring directory = (count == 2 || reportFailure) ? arguments[1] : L"";
    LocalFree(arguments);
    if (directory.size() < 3 || directory[1] != L':' || directory[2] != L'\\')
        return Failure(1, ERROR_INVALID_PARAMETER);
    const int result = StartTYPouch(directory);
    if (result && reportFailure)
    {
        const std::wstring message = L"TYPouch 已安装，自动启动失败（阶段 " +
            std::to_wstring(result >> 16) + L"，错误代码 " + std::to_wstring(result & 0xffff) +
            L"）。请从开始菜单打开 TYPouch。";
        MessageBoxW(nullptr, message.c_str(), L"TYPouch", MB_OK | MB_ICONWARNING);
    }
    return result;
}

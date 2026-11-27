#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shlobj.h>
#include <knownfolders.h>
#include <string>

static constexpr wchar_t InstallFolder[] = L"\\TYPouch Input Host";
static constexpr wchar_t LauncherName[] = L"\\TYPouch.InputHost.exe";
static constexpr wchar_t WorkerName[] = L"\\TYPouch.FlyingMouse.InputHost.exe";

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR arguments, int)
{
    PWSTR programFiles = nullptr;
    if (FAILED(SHGetKnownFolderPath(FOLDERID_ProgramFiles, 0, nullptr, &programFiles)))
        return ERROR_PATH_NOT_FOUND;
    const std::wstring directory = std::wstring(programFiles) + InstallFolder;
    CoTaskMemFree(programFiles);
    wchar_t actual[MAX_PATH];
    DWORD length = GetModuleFileNameW(nullptr, actual, ARRAYSIZE(actual));
    if (length == 0 || length >= ARRAYSIZE(actual) ||
        CompareStringOrdinal(actual, length, (directory + LauncherName).c_str(), -1, TRUE) != CSTR_EQUAL)
        return ERROR_ACCESS_DENIED;
    if (!SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_APPLICATION_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32))
        return GetLastError();

    wchar_t windows[MAX_PATH];
    DWORD windowsLength = GetSystemWindowsDirectoryW(windows, ARRAYSIZE(windows));
    if (windowsLength < 3 || windowsLength >= ARRAYSIZE(windows))
        return ERROR_PATH_NOT_FOUND;

    // Elevated workers cannot inherit profiling, startup hook, probing, or path configuration from the user.
    std::wstring environment;
    const auto add = [&environment](const std::wstring& value) {
        environment.append(value);
        environment.push_back(L'\0');
    };
    add(L"DOTNET_EnableDiagnostics=0");
    add(L"DOTNET_EnableStartupHooks=0");
    add(std::wstring(L"PATH=") + windows + L"\\System32");
    add(L"SystemDrive=" + std::wstring(windows, 2));
    add(std::wstring(L"SystemRoot=") + windows);
    add(std::wstring(L"WINDIR=") + windows);
    environment.push_back(L'\0');

    HANDLE job = CreateJobObjectW(nullptr, nullptr);
    if (!job)
        return GetLastError();
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
    limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
    if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, &limits, sizeof(limits)))
    {
        DWORD error = GetLastError();
        CloseHandle(job);
        return error;
    }

    const std::wstring worker = directory + WorkerName;
    const DWORD directoryAttributes = GetFileAttributesW(directory.c_str());
    const DWORD workerAttributes = GetFileAttributesW(worker.c_str());
    if (directoryAttributes == INVALID_FILE_ATTRIBUTES || workerAttributes == INVALID_FILE_ATTRIBUTES ||
        (directoryAttributes & FILE_ATTRIBUTE_REPARSE_POINT) || (workerAttributes & FILE_ATTRIBUTE_REPARSE_POINT))
        return ERROR_ACCESS_DENIED;
    std::wstring command = L"\"" + worker + L"\" " + arguments;
    STARTUPINFOW startup{};
    startup.cb = sizeof(startup);
    PROCESS_INFORMATION process{};
    if (!CreateProcessW(worker.c_str(), command.data(), nullptr, nullptr, FALSE,
        CREATE_UNICODE_ENVIRONMENT | CREATE_SUSPENDED, environment.data(), directory.c_str(), &startup, &process))
    {
        DWORD error = GetLastError();
        CloseHandle(job);
        return error;
    }

    DWORD result = ERROR_ACCESS_DENIED;
    if (AssignProcessToJobObject(job, process.hProcess) && ResumeThread(process.hThread) != static_cast<DWORD>(-1))
    {
        WaitForSingleObject(process.hProcess, INFINITE);
        GetExitCodeProcess(process.hProcess, &result);
    }
    else
    {
        result = GetLastError();
        TerminateProcess(process.hProcess, result);
    }
    CloseHandle(process.hThread);
    CloseHandle(process.hProcess);
    CloseHandle(job);
    return result;
}

#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>
#include <tlhelp32.h>
#include <cstdlib>
#include <cwchar>

#pragma comment(lib, "kernel32.lib")
#pragma comment(lib, "shell32.lib")

// ============================================================================
// xNvoid.Helper.x86.exe
// Minimal 32-bit WOW64 bridge invoked by xNvoid (x64) ONLY when targeting a
// 32-bit WOW64 application:
//   Usage: xNvoid.Helper.x86.exe <pid> <full_path_to_xNvoid.Agent.x86.dll>
// Avoids fragile manual 32-bit PEB parsing from 64-bit code and uses zero shellcode.
// ============================================================================

static bool IsModuleAlreadyLoaded(DWORD pid, const wchar_t* dllPath) {
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, pid);
    if (snap == INVALID_HANDLE_VALUE) return false;

    const wchar_t* fileName = wcsrchr(dllPath, L'\\');
    fileName = fileName ? (fileName + 1) : dllPath;

    MODULEENTRY32W me{sizeof(me)};
    bool found = false;
    if (Module32FirstW(snap, &me)) {
        do {
            if (_wcsicmp(me.szModule, fileName) == 0 || _wcsicmp(me.szExePath, dllPath) == 0) {
                found = true;
                break;
            }
        } while (Module32NextW(snap, &me));
    }
    CloseHandle(snap);
    return found;
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int) {
    int argc = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (!argv || argc < 3) return 2;

    DWORD pid = static_cast<DWORD>(_wtoi(argv[1]));
    const wchar_t* dllPath = argv[2];
    if (pid == 0 || GetFileAttributesW(dllPath) == INVALID_FILE_ATTRIBUTES) {
        LocalFree(argv);
        return 3;
    }

    if (IsModuleAlreadyLoaded(pid, dllPath)) {
        LocalFree(argv);
        return 0;
    }

    HANDLE hProc = OpenProcess(
        PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION | PROCESS_VM_WRITE | PROCESS_VM_READ,
        FALSE, pid);
    if (!hProc) {
        LocalFree(argv);
        return static_cast<int>(GetLastError());
    }

    size_t bytes = (wcslen(dllPath) + 1) * sizeof(wchar_t);
    void* remoteMem = VirtualAllocEx(hProc, nullptr, bytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!remoteMem) {
        DWORD err = GetLastError();
        CloseHandle(hProc);
        LocalFree(argv);
        return static_cast<int>(err);
    }

    SIZE_T written = 0;
    if (!WriteProcessMemory(hProc, remoteMem, dllPath, bytes, &written) || written != bytes) {
        DWORD err = GetLastError();
        VirtualFreeEx(hProc, remoteMem, 0, MEM_RELEASE);
        CloseHandle(hProc);
        LocalFree(argv);
        return static_cast<int>(err);
    }

    auto fnLoadLib = reinterpret_cast<LPTHREAD_START_ROUTINE>(
        GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "LoadLibraryW"));

    HANDLE hThread = CreateRemoteThread(hProc, nullptr, 0, fnLoadLib, remoteMem, 0, nullptr);
    if (!hThread) {
        DWORD err = GetLastError();
        VirtualFreeEx(hProc, remoteMem, 0, MEM_RELEASE);
        CloseHandle(hProc);
        LocalFree(argv);
        return static_cast<int>(err);
    }

    WaitForSingleObject(hThread, 4000);
    DWORD exitCode = 0;
    GetExitCodeThread(hThread, &exitCode);

    CloseHandle(hThread);
    VirtualFreeEx(hProc, remoteMem, 0, MEM_RELEASE);
    CloseHandle(hProc);
    LocalFree(argv);

    return exitCode != 0 ? 0 : 4;
}

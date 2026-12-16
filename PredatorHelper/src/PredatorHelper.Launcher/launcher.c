/*
 * PredatorHelperLauncher.exe: what the Start with Windows logon task runs.
 *
 * The task starts its program elevated, in the signed-in user's environment, and any program the
 * user runs can change that environment (HKCU\Environment) without admin rights. Several variables
 * make a .NET app load code from wherever they point: DOTNET_STARTUP_HOOKS, CORECLR_PROFILER_PATH,
 * DOTNET_ADDITIONAL_DEPS, and %ProgramFiles% / %ProgramFiles(x86)%, through which the .NET host
 * finds its install and servicing folders. No setting inside the app can stop all of them, because
 * they act before its first line of code runs.
 *
 * So the task runs this small native program instead. It starts PredatorHelper.exe from its own
 * folder with those variables removed and the machine path variables taken from the system
 * environment, waits for it, and exits with its exit code, so the task still runs as long as the app.
 */
#include <windows.h>
#include <userenv.h>
#include <stdlib.h>
#include <wchar.h>

#include "launcher_env.h"

#define TARGET_NAME L"PredatorHelper.exe"

static void show_error(const wchar_t *what, const wchar_t *path, DWORD error)
{
    wchar_t *reason = NULL;
    wchar_t message[2048];
    FormatMessageW(
        FORMAT_MESSAGE_ALLOCATE_BUFFER | FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS,
        NULL, error, 0, (wchar_t *)&reason, 0, NULL);
    _snwprintf(message, sizeof message / sizeof message[0] - 1,
        L"PredatorHelper couldn't start.\n\n%ls\n%ls\n\n%ls (error %lu)",
        what, path != NULL ? path : L"", reason != NULL ? reason : L"", (unsigned long)error);
    message[sizeof message / sizeof message[0] - 1] = L'\0';
    MessageBoxW(NULL, message, L"PredatorHelper", MB_OK | MB_ICONERROR);
    if (reason != NULL)
    {
        LocalFree(reason);
    }
}

/* Full path of this exe; NULL on failure. Grows the buffer so long install paths work. */
static wchar_t *own_path(void)
{
    DWORD size = MAX_PATH;
    for (;;)
    {
        wchar_t *buffer = malloc(size * sizeof *buffer);
        DWORD length;
        if (buffer == NULL)
        {
            return NULL;
        }
        length = GetModuleFileNameW(NULL, buffer, size);
        if (length == 0)
        {
            free(buffer);
            return NULL;
        }
        if (length < size)
        {
            return buffer;
        }
        free(buffer);
        if (size >= 32768)
        {
            SetLastError(ERROR_FILENAME_EXCED_RANGE);
            return NULL;
        }
        size *= 2;
    }
}

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE previous, PWSTR command_line, int show)
{
    wchar_t *self, *slash, *target = NULL, *child_command_line = NULL, *environment = NULL;
    wchar_t *current_environment;
    void *system_environment = NULL;
    STARTUPINFOW startup;
    PROCESS_INFORMATION process;
    DWORD exit_code = 1;
    (void)instance;
    (void)previous;
    (void)command_line;
    (void)show;

    /* Only System32 for any DLL loaded from here on, never the current or PATH folders. */
    SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32);

    self = own_path();
    if (self == NULL)
    {
        show_error(L"Couldn't find the launcher's own folder.", NULL, GetLastError());
        return 1;
    }
    slash = wcsrchr(self, L'\\');
    if (slash == NULL)
    {
        show_error(L"Couldn't find the launcher's own folder.", self, ERROR_BAD_PATHNAME);
        free(self);
        return 1;
    }
    slash[1] = L'\0'; /* self is now the folder, with a trailing backslash */

    target = malloc((wcslen(self) + wcslen(TARGET_NAME) + 1) * sizeof *target);
    if (target == NULL)
    {
        free(self);
        return 1;
    }
    wcscpy(target, self);
    wcscat(target, TARGET_NAME);

    /* System variables only: no user token means no HKCU\Environment. */
    if (!CreateEnvironmentBlock(&system_environment, NULL, FALSE))
    {
        system_environment = NULL;
    }
    current_environment = GetEnvironmentStringsW();
    environment = launcher_build_environment(current_environment, system_environment);
    child_command_line = launcher_build_command_line(target, GetCommandLineW());
    if (current_environment != NULL)
    {
        FreeEnvironmentStringsW(current_environment);
    }
    if (system_environment != NULL)
    {
        DestroyEnvironmentBlock(system_environment);
    }
    if (environment == NULL || child_command_line == NULL)
    {
        show_error(L"Out of memory.", NULL, ERROR_NOT_ENOUGH_MEMORY);
        goto done;
    }

    ZeroMemory(&startup, sizeof startup);
    startup.cb = sizeof startup;
    ZeroMemory(&process, sizeof process);
    if (!CreateProcessW(target, child_command_line, NULL, NULL, FALSE, CREATE_UNICODE_ENVIRONMENT,
            environment, self, &startup, &process))
    {
        show_error(L"Couldn't start", target, GetLastError());
        goto done;
    }

    CloseHandle(process.hThread);
    WaitForSingleObject(process.hProcess, INFINITE);
    if (!GetExitCodeProcess(process.hProcess, &exit_code))
    {
        exit_code = 1;
    }
    CloseHandle(process.hProcess);

done:
    free(environment);
    free(child_command_line);
    free(target);
    free(self);
    return (int)exit_code;
}

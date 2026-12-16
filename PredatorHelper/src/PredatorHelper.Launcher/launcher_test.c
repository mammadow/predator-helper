/*
 * Tests for PredatorHelperLauncher.
 *
 *   launcher_test.exe                         unit tests of launcher_env.c
 *   launcher_test.exe <PredatorHelperLauncher.exe>
 *                                             unit tests, then an end-to-end run: copies the launcher
 *                                             and this exe (as PredatorHelper.exe) into a temp folder,
 *                                             starts the launcher with a hostile environment and checks
 *                                             what reached the child.
 *
 * Run as PredatorHelper.exe, this program is that child: it writes its command line and environment
 * to the file named by PH_LAUNCHER_TEST_DUMP and exits with ChildExitCode.
 */
#include <windows.h>
#include <shellapi.h>
#include <userenv.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

#include "launcher_env.h"

enum { ChildExitCode = 77 };

static int failures;

#define CHECK(cond) check((cond) != 0, #cond, __LINE__)

static void check(int ok, const char *what, int line)
{
    if (!ok)
    {
        fprintf(stderr, "FAIL line %d: %s\n", line, what);
        failures++;
    }
}

/* Compares a double-NUL-terminated block with a NULL-terminated list of entries. */
static int block_equals(const wchar_t *block, const wchar_t *const *expected)
{
    size_t i = 0;
    for (; *block != L'\0'; block += wcslen(block) + 1, i++)
    {
        if (expected[i] == NULL || wcscmp(block, expected[i]) != 0)
        {
            fprintf(stderr, "  entry %u: got \"%ls\", expected \"%ls\"\n", (unsigned)i, block,
                expected[i] != NULL ? expected[i] : L"<end>");
            return 0;
        }
    }
    return expected[i] == NULL;
}

static void test_runtime_variables(void)
{
    CHECK(launcher_is_runtime_variable(L"DOTNET_STARTUP_HOOKS=C:\\hook.dll"));
    CHECK(launcher_is_runtime_variable(L"dotnet_root=C:\\x"));
    CHECK(launcher_is_runtime_variable(L"DOTNET_ROOT_X64=C:\\x"));
    CHECK(launcher_is_runtime_variable(L"_DOTNET_TEST_DEFAULT_INSTALL_PATH=C:\\x"));
    CHECK(launcher_is_runtime_variable(L"COMPlus_EnableDiagnostics=1"));
    CHECK(launcher_is_runtime_variable(L"CORECLR_PROFILER_PATH=C:\\p.dll"));
    CHECK(launcher_is_runtime_variable(L"COREHOST_TRACEFILE=C:\\t.txt"));
    CHECK(launcher_is_runtime_variable(L"CORE_SERVICING=C:\\svc"));
    CHECK(launcher_is_runtime_variable(L"COR_PROFILER={00000000-0000-0000-0000-000000000000}"));
    CHECK(launcher_is_runtime_variable(L"DOTNET_=1"));

    CHECK(!launcher_is_runtime_variable(L"DOTNET=1"));
    CHECK(!launcher_is_runtime_variable(L"DOTNETX_A=1"));
    CHECK(!launcher_is_runtime_variable(L"CORPORATE_PROXY=1"));
    CHECK(!launcher_is_runtime_variable(L"CORECLRX=1"));
    CHECK(!launcher_is_runtime_variable(L"TEMP=C:\\DOTNET_X"));
    CHECK(!launcher_is_runtime_variable(L"=C:=C:\\DOTNET_"));
    CHECK(!launcher_is_runtime_variable(L"PATH=C:\\Windows"));
}

static void test_machine_variables(void)
{
    CHECK(launcher_is_machine_variable(L"Path=C:\\Windows"));
    CHECK(launcher_is_machine_variable(L"PATH=C:\\Windows"));
    CHECK(launcher_is_machine_variable(L"ProgramFiles=C:\\Program Files"));
    CHECK(launcher_is_machine_variable(L"PROGRAMFILES(X86)=C:\\Program Files (x86)"));
    CHECK(launcher_is_machine_variable(L"SystemRoot=C:\\Windows"));
    CHECK(launcher_is_machine_variable(L"ProgramData=C:\\ProgramData"));

    CHECK(!launcher_is_machine_variable(L"ProgramFilesX=1"));
    CHECK(!launcher_is_machine_variable(L"Program=1"));
    CHECK(!launcher_is_machine_variable(L"TEMP=C:\\Temp"));
    CHECK(!launcher_is_machine_variable(L"USERPROFILE=C:\\Users\\u"));
}

static void test_build_environment(void)
{
    static const wchar_t current[] =
        L"=C:=C:\\work\0"
        L"COMPlus_EnableDiagnostics=1\0"
        L"DOTNET_ROOT=C:\\evil\0"
        L"Path=C:\\Users\\u\\bin;C:\\Windows\\system32\0"
        L"ProgramFiles=C:\\evil\0"
        L"TEMP=C:\\Users\\u\\Temp\0"
        L"zed=1\0";
    static const wchar_t system[] =
        L"Path=C:\\Windows\\system32\0"
        L"ProgramFiles=C:\\Program Files\0"
        L"USERNAME=SYSTEM\0"
        L"windir=C:\\Windows\0";
    static const wchar_t *const expected[] = {
        L"=C:=C:\\work",
        L"Path=C:\\Windows\\system32",
        L"ProgramFiles=C:\\Program Files",
        L"TEMP=C:\\Users\\u\\Temp",
        L"windir=C:\\Windows",
        L"zed=1",
        NULL,
    };
    static const wchar_t *const expected_without_system[] = {
        L"=C:=C:\\work",
        L"TEMP=C:\\Users\\u\\Temp",
        L"zed=1",
        NULL,
    };
    static const wchar_t *const empty[] = { NULL };
    wchar_t *built;

    built = launcher_build_environment(current, system);
    CHECK(built != NULL && block_equals(built, expected));
    free(built);

    /* Without a system block, machine variables are dropped rather than taken from the user. */
    built = launcher_build_environment(current, NULL);
    CHECK(built != NULL && block_equals(built, expected_without_system));
    free(built);

    built = launcher_build_environment(L"DOTNET_ROOT=C:\\evil\0", NULL);
    CHECK(built != NULL && block_equals(built, empty) && built[1] == L'\0');
    free(built);
}

static void expect_command_line(const wchar_t *own, const wchar_t *expected, int line)
{
    wchar_t *built = launcher_build_command_line(L"C:\\Program Files\\PredatorHelper\\PredatorHelper.exe", own);
    int ok = built != NULL && wcscmp(built, expected) == 0;
    if (!ok)
    {
        fprintf(stderr, "  own command line \"%ls\" gave \"%ls\"\n", own, built != NULL ? built : L"<null>");
    }
    check(ok, "command line", line);
    free(built);
}

static void test_build_command_line(void)
{
    const wchar_t *exe = L"\"C:\\Program Files\\PredatorHelper\\PredatorHelper.exe\"";
    wchar_t expected[512];

    swprintf(expected, 512, L"%ls --minimized", exe);
    expect_command_line(L"\"C:\\Program Files\\PredatorHelper\\PredatorHelperLauncher.exe\" --minimized", expected, __LINE__);
    expect_command_line(L"C:\\PH\\PredatorHelperLauncher.exe   --minimized", expected, __LINE__);

    swprintf(expected, 512, L"%ls --a \"b c\" d\\\"e", exe);
    expect_command_line(L"PredatorHelperLauncher.exe --a \"b c\" d\\\"e", expected, __LINE__);

    expect_command_line(L"\"C:\\PH\\PredatorHelperLauncher.exe\"", exe, __LINE__);
    expect_command_line(L"PredatorHelperLauncher.exe", exe, __LINE__);
    expect_command_line(L"", exe, __LINE__);
}

/* ---------- end-to-end ---------- */

static int ends_with_ignore_case(const wchar_t *s, const wchar_t *suffix)
{
    size_t ls = wcslen(s), lx = wcslen(suffix);
    return ls >= lx && _wcsicmp(s + ls - lx, suffix) == 0;
}

/* Child mode: dump "<command line>\0<environment block>" as raw UTF-16. */
static int run_as_child(void)
{
    wchar_t path[MAX_PATH];
    const wchar_t *command_line = GetCommandLineW();
    wchar_t *environment = GetEnvironmentStringsW();
    const wchar_t *p;
    FILE *f;
    if (GetEnvironmentVariableW(L"PH_LAUNCHER_TEST_DUMP", path, MAX_PATH) == 0 || environment == NULL)
    {
        return 2;
    }
    f = _wfopen(path, L"wb");
    if (f == NULL)
    {
        return 3;
    }
    fwrite(command_line, sizeof(wchar_t), wcslen(command_line) + 1, f);
    for (p = environment; *p != L'\0'; p += wcslen(p) + 1)
    {
        fwrite(p, sizeof(wchar_t), wcslen(p) + 1, f);
    }
    fwrite(L"", sizeof(wchar_t), 1, f);
    fclose(f);
    FreeEnvironmentStringsW(environment);
    return ChildExitCode;
}

/* Value of name in a block, or NULL. */
static const wchar_t *find_value(const wchar_t *block, const wchar_t *name)
{
    size_t length = wcslen(name);
    for (; block != NULL && *block != L'\0'; block += wcslen(block) + 1)
    {
        if (_wcsnicmp(block, name, length) == 0 && block[length] == L'=')
        {
            return block + length + 1;
        }
    }
    return NULL;
}

static int same_value(const wchar_t *a, const wchar_t *b)
{
    return (a == NULL && b == NULL) || (a != NULL && b != NULL && wcscmp(a, b) == 0);
}

static void test_end_to_end(const wchar_t *launcher)
{
    wchar_t self[MAX_PATH], temp[MAX_PATH], dir[MAX_PATH], copied_launcher[MAX_PATH], copied_target[MAX_PATH];
    wchar_t dump[MAX_PATH], command_line[1024], old_path[8192], hostile_path[8300];
    void *system_environment = NULL;
    STARTUPINFOW startup;
    PROCESS_INFORMATION process;
    DWORD exit_code = 0;
    wchar_t *data = NULL;
    FILE *f;
    long bytes;

    GetModuleFileNameW(NULL, self, MAX_PATH);
    GetTempPathW(MAX_PATH, temp);
    swprintf(dir, MAX_PATH, L"%lsph-launcher-test-%lu", temp, GetCurrentProcessId());
    swprintf(copied_launcher, MAX_PATH, L"%ls\\PredatorHelperLauncher.exe", dir);
    swprintf(copied_target, MAX_PATH, L"%ls\\PredatorHelper.exe", dir);
    swprintf(dump, MAX_PATH, L"%ls\\dump.bin", dir);

    CreateDirectoryW(dir, NULL);
    CHECK(CopyFileW(launcher, copied_launcher, FALSE));
    CHECK(CopyFileW(self, copied_target, FALSE));

    /* A hostile environment, as a non-admin program could leave in HKCU\Environment. */
    SetEnvironmentVariableW(L"DOTNET_STARTUP_HOOKS", L"C:\\evil\\hook.dll");
    SetEnvironmentVariableW(L"DOTNET_ROOT", L"C:\\evil");
    SetEnvironmentVariableW(L"DOTNET_ADDITIONAL_DEPS", L"C:\\evil\\x.deps.json");
    SetEnvironmentVariableW(L"CORECLR_ENABLE_PROFILING", L"1");
    SetEnvironmentVariableW(L"CORECLR_PROFILER_PATH", L"C:\\evil\\profiler.dll");
    SetEnvironmentVariableW(L"COMPlus_EnableDiagnostics", L"1");
    SetEnvironmentVariableW(L"COREHOST_TRACEFILE", L"C:\\evil\\trace.txt");
    SetEnvironmentVariableW(L"COR_PROFILER_PATH", L"C:\\evil\\profiler.dll");
    SetEnvironmentVariableW(L"ProgramFiles", L"C:\\evil");
    SetEnvironmentVariableW(L"ProgramFiles(x86)", L"C:\\evil");
    GetEnvironmentVariableW(L"PATH", old_path, 8192);
    swprintf(hostile_path, 8300, L"C:\\evil;%ls", old_path);
    SetEnvironmentVariableW(L"PATH", hostile_path);
    /* Kept: an ordinary variable, the dump path, and RunAsInvoker so a non-admin test run can start
       the requireAdministrator launcher (it changes nothing when the test already runs elevated). */
    SetEnvironmentVariableW(L"PH_LAUNCHER_TEST_KEEP", L"kept");
    SetEnvironmentVariableW(L"PH_LAUNCHER_TEST_DUMP", dump);
    SetEnvironmentVariableW(L"__COMPAT_LAYER", L"RunAsInvoker");

    swprintf(command_line, 1024, L"\"%ls\" --minimized \"two words\" tail\\\"quote", copied_launcher);
    ZeroMemory(&startup, sizeof startup);
    startup.cb = sizeof startup;
    if (!CreateProcessW(copied_launcher, command_line, NULL, NULL, FALSE, 0, NULL, dir, &startup, &process))
    {
        fprintf(stderr, "  CreateProcess(launcher) failed: %lu\n", GetLastError());
        CHECK(!"launcher started");
        goto cleanup;
    }
    WaitForSingleObject(process.hProcess, 60000);
    GetExitCodeProcess(process.hProcess, &exit_code);
    CloseHandle(process.hThread);
    CloseHandle(process.hProcess);
    CHECK(exit_code == ChildExitCode);

    f = _wfopen(dump, L"rb");
    CHECK(f != NULL);
    if (f == NULL)
    {
        goto cleanup;
    }
    fseek(f, 0, SEEK_END);
    bytes = ftell(f);
    fseek(f, 0, SEEK_SET);
    data = calloc((size_t)bytes / sizeof(wchar_t) + 2, sizeof(wchar_t));
    if (data != NULL)
    {
        fread(data, 1, (size_t)bytes, f);
    }
    fclose(f);
    if (data == NULL)
    {
        goto cleanup;
    }

    {
        const wchar_t *child_command_line = data;
        const wchar_t *child_environment = data + wcslen(data) + 1;
        const wchar_t *p;
        int argc = 0;
        wchar_t **argv = CommandLineToArgvW(child_command_line, &argc);

        CHECK(argv != NULL && argc == 4);
        if (argv != NULL && argc == 4)
        {
            CHECK(_wcsicmp(argv[0], copied_target) == 0);
            CHECK(wcscmp(argv[1], L"--minimized") == 0);
            CHECK(wcscmp(argv[2], L"two words") == 0);
            CHECK(wcscmp(argv[3], L"tail\"quote") == 0);
        }
        LocalFree(argv);

        for (p = child_environment; *p != L'\0'; p += wcslen(p) + 1)
        {
            if (launcher_is_runtime_variable(p))
            {
                fprintf(stderr, "  runtime variable reached the child: %ls\n", p);
                CHECK(!"no runtime variables in the child");
            }
        }
        CHECK(same_value(find_value(child_environment, L"PH_LAUNCHER_TEST_KEEP"), L"kept"));

        if (CreateEnvironmentBlock(&system_environment, NULL, FALSE))
        {
            CHECK(find_value(system_environment, L"ProgramFiles") != NULL);
            CHECK(same_value(find_value(child_environment, L"ProgramFiles"), find_value(system_environment, L"ProgramFiles")));
            CHECK(same_value(find_value(child_environment, L"ProgramFiles(x86)"), find_value(system_environment, L"ProgramFiles(x86)")));
            CHECK(same_value(find_value(child_environment, L"PATH"), find_value(system_environment, L"PATH")));
            DestroyEnvironmentBlock(system_environment);
        }
        else
        {
            CHECK(!"CreateEnvironmentBlock");
        }
    }

cleanup:
    free(data);
    DeleteFileW(dump);
    DeleteFileW(copied_launcher);
    DeleteFileW(copied_target);
    RemoveDirectoryW(dir);
}

int wmain(int argc, wchar_t **argv)
{
    wchar_t self[MAX_PATH];
    GetModuleFileNameW(NULL, self, MAX_PATH);
    if (ends_with_ignore_case(self, L"\\PredatorHelper.exe"))
    {
        return run_as_child();
    }

    test_runtime_variables();
    test_machine_variables();
    test_build_environment();
    test_build_command_line();
    if (argc > 1)
    {
        test_end_to_end(argv[1]);
    }

    if (failures != 0)
    {
        fprintf(stderr, "%d check(s) failed\n", failures);
        return 1;
    }
    printf("launcher tests passed%s\n", argc > 1 ? " (with end-to-end run)" : "");
    return 0;
}

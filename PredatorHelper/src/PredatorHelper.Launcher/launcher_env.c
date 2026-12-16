/* See launcher_env.h. */
#include "launcher_env.h"

#include <stdlib.h>
#include <string.h>

/* Variable names compare case-insensitively; they are ASCII in practice, so fold only A-Z. */
static wchar_t fold(wchar_t c)
{
    return (c >= L'a' && c <= L'z') ? (wchar_t)(c - L'a' + L'A') : c;
}

/* Length of the name in "NAME=value". A leading '=' belongs to the name ("=C:=C:\dir" entries). */
static size_t name_length(const wchar_t *entry)
{
    const wchar_t *eq = entry[0] != L'\0' ? wcschr(entry + 1, L'=') : NULL;
    return eq != NULL ? (size_t)(eq - entry) : wcslen(entry);
}

static int name_has_prefix(const wchar_t *entry, const wchar_t *prefix)
{
    size_t length = name_length(entry);
    size_t i;
    for (i = 0; prefix[i] != L'\0'; i++)
    {
        if (i >= length || fold(entry[i]) != fold(prefix[i]))
        {
            return 0;
        }
    }
    return 1;
}

static int name_equals(const wchar_t *entry, const wchar_t *name)
{
    return name_length(entry) == wcslen(name) && name_has_prefix(entry, name);
}

int launcher_is_runtime_variable(const wchar_t *entry)
{
    static const wchar_t *const prefixes[] = {
        L"DOTNET_",   /* host and runtime settings, DOTNET_STARTUP_HOOKS, DOTNET_ROOT, DOTNET_ADDITIONAL_DEPS ... */
        L"_DOTNET_",  /* host test overrides (disabled in shipped hosts, dropped anyway) */
        L"COMPLUS_",  /* older spelling of the runtime's DOTNET_ settings */
        L"CORECLR_",  /* CORECLR_ENABLE_PROFILING, CORECLR_PROFILER_PATH: loads a profiler DLL */
        L"COREHOST_", /* COREHOST_TRACEFILE: the host writes a trace file wherever this points */
        L"CORE_",     /* CORE_SERVICING, CORE_BREADCRUMBS */
        L"COR_",      /* .NET Framework profiler (COR_PROFILER_PATH), for programs PredatorHelper starts */
    };
    size_t i;
    for (i = 0; i < sizeof prefixes / sizeof prefixes[0]; i++)
    {
        if (name_has_prefix(entry, prefixes[i]))
        {
            return 1;
        }
    }
    return 0;
}

int launcher_is_machine_variable(const wchar_t *entry)
{
    static const wchar_t *const names[] = {
        L"ProgramFiles", L"ProgramFiles(x86)", L"ProgramW6432",
        L"CommonProgramFiles", L"CommonProgramFiles(x86)", L"CommonProgramW6432",
        L"ProgramData", L"ALLUSERSPROFILE", L"SystemRoot", L"windir", L"SystemDrive",
        L"ComSpec", L"PATH", L"PATHEXT",
    };
    size_t i;
    for (i = 0; i < sizeof names / sizeof names[0]; i++)
    {
        if (name_equals(entry, names[i]))
        {
            return 1;
        }
    }
    return 0;
}

static int compare_entries(const void *a, const void *b)
{
    const wchar_t *x = *(const wchar_t *const *)a;
    const wchar_t *y = *(const wchar_t *const *)b;
    size_t xl = name_length(x), yl = name_length(y), i;
    for (i = 0; i < xl && i < yl; i++)
    {
        wchar_t cx = fold(x[i]), cy = fold(y[i]);
        if (cx != cy)
        {
            return cx < cy ? -1 : 1;
        }
    }
    return xl == yl ? 0 : (xl < yl ? -1 : 1);
}

static size_t count_entries(const wchar_t *block)
{
    size_t n = 0;
    while (block != NULL && *block != L'\0')
    {
        n++;
        block += wcslen(block) + 1;
    }
    return n;
}

wchar_t *launcher_build_environment(const wchar_t *current, const wchar_t *system)
{
    size_t capacity = count_entries(current) + count_entries(system);
    const wchar_t **kept = malloc((capacity + 1) * sizeof *kept);
    size_t count = 0, chars = 1, i;
    const wchar_t *p;
    wchar_t *result, *out;
    if (kept == NULL)
    {
        return NULL;
    }

    for (p = current; p != NULL && *p != L'\0'; p += wcslen(p) + 1)
    {
        if (!launcher_is_runtime_variable(p) && !launcher_is_machine_variable(p))
        {
            kept[count++] = p;
        }
    }
    for (p = system; p != NULL && *p != L'\0'; p += wcslen(p) + 1)
    {
        if (launcher_is_machine_variable(p))
        {
            kept[count++] = p;
        }
    }

    qsort(kept, count, sizeof *kept, compare_entries);

    for (i = 0; i < count; i++)
    {
        chars += wcslen(kept[i]) + 1;
    }
    /* An empty block still needs two NULs. */
    if (count == 0)
    {
        chars = 2;
    }

    result = malloc(chars * sizeof *result);
    if (result != NULL)
    {
        out = result;
        for (i = 0; i < count; i++)
        {
            size_t len = wcslen(kept[i]) + 1;
            memcpy(out, kept[i], len * sizeof *out);
            out += len;
        }
        if (count == 0)
        {
            *out++ = L'\0';
        }
        *out = L'\0';
    }
    free(kept);
    return result;
}

wchar_t *launcher_build_command_line(const wchar_t *exe_path, const wchar_t *own_command_line)
{
    const wchar_t *args = own_command_line != NULL ? own_command_line : L"";
    size_t length;
    wchar_t *result;

    /* Skip argv[0]: up to the closing quote if it starts with one, else up to the first blank. */
    if (*args == L'"')
    {
        args++;
        while (*args != L'\0' && *args != L'"')
        {
            args++;
        }
        if (*args == L'"')
        {
            args++;
        }
    }
    else
    {
        while (*args != L'\0' && *args != L' ' && *args != L'\t')
        {
            args++;
        }
    }
    while (*args == L' ' || *args == L'\t')
    {
        args++;
    }

    length = wcslen(exe_path) + wcslen(args) + 4; /* two quotes, a space, the NUL */
    result = malloc(length * sizeof *result);
    if (result == NULL)
    {
        return NULL;
    }
    result[0] = L'"';
    wcscpy(result + 1, exe_path);
    wcscat(result, L"\"");
    if (*args != L'\0')
    {
        wcscat(result, L" ");
        wcscat(result, args);
    }
    return result;
}

/*
 * Pure helpers for PredatorHelperLauncher: building the child's environment block and command line.
 * Kept free of process and file APIs so launcher_test.c can check them directly.
 */
#ifndef PREDATORHELPER_LAUNCHER_ENV_H
#define PREDATORHELPER_LAUNCHER_ENV_H

#include <wchar.h>

/*
 * Nonzero if the "NAME=value" entry configures the .NET host or runtime (DOTNET_*, COMPlus_*,
 * CORECLR_*, COREHOST_*, ...). Those can load code, so the launcher drops them.
 */
int launcher_is_runtime_variable(const wchar_t *entry);

/*
 * Nonzero if the entry is a machine-wide path variable (ProgramFiles, SystemRoot, PATH, ...). The
 * launcher takes those from the system environment, never from the user's: the .NET host finds its
 * install and servicing folders through %ProgramFiles% and %ProgramFiles(x86)%.
 */
int launcher_is_machine_variable(const wchar_t *entry);

/*
 * Builds the environment block for PredatorHelper.exe from the launcher's own block (current) and the
 * system-only block (system, from CreateEnvironmentBlock without a user token; may be NULL):
 *   - runtime variables are dropped,
 *   - machine variables come only from the system block,
 *   - everything else is kept.
 * Both inputs and the result are double-NUL-terminated "NAME=value" lists; the result is sorted by
 * name, ignoring case, as CreateProcess expects. Returns NULL when out of memory. Free with free().
 */
wchar_t *launcher_build_environment(const wchar_t *current, const wchar_t *system);

/*
 * Returns "\"<exe_path>\"<args>", where <args> is everything in own_command_line after the launcher's
 * own program name (split the way CommandLineToArgvW splits argv[0]), so arguments reach
 * PredatorHelper.exe exactly as they were passed. Returns NULL when out of memory. Free with free().
 */
wchar_t *launcher_build_command_line(const wchar_t *exe_path, const wchar_t *own_command_line);

#endif

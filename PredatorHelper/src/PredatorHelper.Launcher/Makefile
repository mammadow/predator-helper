# PredatorHelperLauncher.exe, the program the Start with Windows task runs (see launcher.c).
# Windows only, MinGW-w64:  mingw32-make -C PredatorHelper/src/PredatorHelper.Launcher [test]
# The release copies PredatorHelperLauncher.exe into both PredatorHelper zips, next to PredatorHelper.exe.

CC = gcc
WINDRES = windres
CFLAGS ?= -O2 -Wall -Wextra
# Static runtime: the launcher depends only on system DLLs.
LDFLAGS = -municode -static
LDLIBS = -luserenv

LAUNCHER = PredatorHelperLauncher.exe
TESTS = launcher_test.exe

all: $(LAUNCHER)

launcher.res: launcher.rc launcher.manifest ../PredatorHelper.App/Assets/PredatorHelper.ico
	$(WINDRES) launcher.rc -O coff -o $@

$(LAUNCHER): launcher.c launcher_env.c launcher_env.h launcher.res
	$(CC) $(CFLAGS) -mwindows $(LDFLAGS) -o $@ launcher.c launcher_env.c launcher.res $(LDLIBS)

$(TESTS): launcher_test.c launcher_env.c launcher_env.h
	$(CC) $(CFLAGS) $(LDFLAGS) -o $@ launcher_test.c launcher_env.c $(LDLIBS) -lshell32

# Unit tests, then an end-to-end run of the real launcher.
test: $(LAUNCHER) $(TESTS)
	$(TESTS) $(LAUNCHER)

clean:
	rm -f $(LAUNCHER) $(TESTS) launcher.res

.PHONY: all test clean

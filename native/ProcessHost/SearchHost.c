#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

typedef int (__stdcall *initialize_fn)(const char *, const char *, int, const char **, const char **, void **, unsigned int *);
typedef int (__stdcall *execute_fn)(void *, unsigned int, int, const char **, const char *, unsigned int *);
typedef int (__stdcall *shutdown_fn)(void *, unsigned int, int *);

static int fail(const char *message, int code)
{
    fprintf(stderr, "[CoopSolver worker] %s (0x%x)\n", message, code);
    return 1;
}

static char *utf8(const wchar_t *value)
{
    int length = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, value, -1, NULL, 0, NULL, NULL);
    if (length == 0) return NULL;
    char *result = malloc(length);
    if (result && !WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, value, -1, result, length, NULL, NULL))
    {
        free(result);
        return NULL;
    }
    return result;
}

int wmain(int argc, wchar_t **argv)
{
    if (argc != 3) return fail("Missing game runtime directory or search pipe", 0);
    wchar_t executable[32768], directory[32768], data[32768], path[32768], list[32768];
    DWORD length = GetModuleFileNameW(NULL, executable, _countof(executable));
    if (!length || length == _countof(executable)) return fail("Worker executable path", GetLastError());
    wcscpy_s(directory, _countof(directory), executable);
    wchar_t *separator = wcsrchr(directory, L'\\');
    if (!separator) return fail("Worker base directory", 0);
    *separator = 0;
    length = GetFullPathNameW(argv[1], _countof(data), data, NULL);
    if (!length || length >= _countof(data)) return fail("Game runtime directory", GetLastError());
    if (_snwprintf_s(path, _countof(path), _TRUNCATE, L"%ls\\coreclr.dll", data) < 0)
        return fail("Game runtime path too long", 0);
    HMODULE runtime = LoadLibraryExW(path, NULL, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
    if (!runtime) return fail("Loading game CoreCLR", GetLastError());
    initialize_fn initialize = (initialize_fn)GetProcAddress(runtime, "coreclr_initialize");
    execute_fn execute = (execute_fn)GetProcAddress(runtime, "coreclr_execute_assembly");
    shutdown_fn shutdown = (shutdown_fn)GetProcAddress(runtime, "coreclr_shutdown_2");
    if (!initialize || !execute || !shutdown) return fail("Game CoreCLR hosting functions", GetLastError());

    if (_snwprintf_s(path, _countof(path), _TRUNCATE, L"%ls\\*.dll", data) < 0)
        return fail("Game assembly directory path too long", 0);
    WIN32_FIND_DATAW item;
    HANDLE found = FindFirstFileW(path, &item);
    if (found == INVALID_HANDLE_VALUE) return fail("Listing game runtime assemblies", GetLastError());
    size_t capacity = 16384, used = 0;
    char *assemblies = malloc(capacity);
    if (!assemblies) return fail("Allocating assembly list", 0);
    do
    {
        if (item.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) continue;
        if (_snwprintf_s(path, _countof(path), _TRUNCATE, L"%ls\\%ls", data, item.cFileName) < 0)
            return fail("Assembly path too long", 0);
        char *entry = utf8(path);
        if (!entry) return fail("Encoding assembly path", 0);
        size_t size = strlen(entry);
        if (used + size + 2 > capacity)
        {
            capacity = (used + size + 2) * 2;
            char *grown = realloc(assemblies, capacity);
            if (!grown) return fail("Growing assembly list", 0);
            assemblies = grown;
        }
        memcpy(assemblies + used, entry, size);
        used += size;
        assemblies[used++] = ';';
        free(entry);
    } while (FindNextFileW(found, &item));
    FindClose(found);
    assemblies[used] = 0;

    if (_snwprintf_s(list, _countof(list), _TRUNCATE, L"%ls;%ls\\embedded;%ls\\..\\..\\embedded;%ls",
        directory, directory, directory, data) < 0)
        return fail("Worker assembly search path too long", 0);
    char *apps = utf8(list);
    char *image = utf8(executable);
    char *native = utf8(data);
    if (!apps || !image || !native) return fail("Encoding runtime paths", 0);
    const char *keys[] = { "TRUSTED_PLATFORM_ASSEMBLIES", "APP_PATHS", "NATIVE_DLL_SEARCH_DIRECTORIES" };
    const char *values[] = { assemblies, apps, native };
    void *host;
    unsigned int domain;
    int result = initialize(image, "CoopSolverSearch", 3, keys, values, &host, &domain);
    if (result < 0) return fail("Initializing worker runtime", result);

    if (_snwprintf_s(path, _countof(path), _TRUNCATE, L"%ls\\CoopSolver.Worker.dll", directory) < 0)
        return fail("Worker assembly path too long", 0);
    char *worker = utf8(path);
    if (!worker) return fail("Encoding worker assembly path", 0);
    char *pipe = utf8(argv[2]);
    if (!pipe) return fail("Encoding search pipe name", 0);
    const char *arguments[] = { pipe };
    unsigned int exit_code = 0;
    result = execute(host, domain, 1, arguments, worker, &exit_code);
    if (result < 0) return fail("Running worker assembly", result);
    int latched_exit = (int)exit_code;
    shutdown(host, domain, &latched_exit);
    return (int)exit_code;
}

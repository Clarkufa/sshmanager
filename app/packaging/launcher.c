/* The CFBundleExecutable of «SSH Manager.app» (Remote Manager 2.0): one universal file that starts the .NET build
 * for this Mac, RemoteManager-arm64 or RemoteManager-x64 next to it. The 1.x DMG held one universal app, so the
 * 2.0 one does too (.NET single files cannot be merged with lipo). */
#include <libgen.h>
#include <limits.h>
#include <mach-o/dyld.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/sysctl.h>
#include <unistd.h>

int main(int argc, char **argv)
{
    char self[PATH_MAX], real[PATH_MAX], target[PATH_MAX];
    uint32_t size = sizeof self;
    if (_NSGetExecutablePath(self, &size) != 0 || realpath(self, real) == NULL) return 70;
    int arm = 0;
    size_t length = sizeof arm;
    /* hw.optional.arm64 is 1 on Apple Silicon, also when this launcher runs under Rosetta. */
    if (sysctlbyname("hw.optional.arm64", &arm, &length, NULL, 0) != 0) arm = 0;
    snprintf(target, sizeof target, "%s/RemoteManager-%s", dirname(real), arm ? "arm64" : "x64");
    argv[0] = target;
    execv(target, argv);
    perror(target);
    return 71;
}

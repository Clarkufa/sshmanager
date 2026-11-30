/* rm-pty-helper SLAVE COLUMNS ROWS PROGRAM [ARGS...]
 * Starts PROGRAM with the pseudo terminal SLAVE as its controlling terminal and standard streams.
 * Remote Manager opens the master side; doing setsid/TIOCSCTTY here avoids forking the .NET process. */
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/ioctl.h>
#include <termios.h>
#include <unistd.h>

int main(int argc, char **argv)
{
    if (argc < 5) {
        fprintf(stderr, "usage: rm-pty-helper SLAVE COLUMNS ROWS PROGRAM [ARGS...]\n");
        return 2;
    }
    if (setsid() < 0) { perror("setsid"); return 3; }
    int fd = open(argv[1], O_RDWR);
    if (fd < 0) { perror("open slave"); return 3; }
#ifdef TIOCSCTTY
    if (ioctl(fd, TIOCSCTTY, 0) < 0) { perror("TIOCSCTTY"); return 3; }
#endif
    struct winsize size = { 0 };
    size.ws_col = (unsigned short)atoi(argv[2]);
    size.ws_row = (unsigned short)atoi(argv[3]);
    ioctl(fd, TIOCSWINSZ, &size);
    if (dup2(fd, 0) < 0 || dup2(fd, 1) < 0 || dup2(fd, 2) < 0) { perror("dup2"); return 3; }
    if (fd > 2) close(fd);
    setenv("TERM", "xterm-256color", 1);
    execvp(argv[4], &argv[4]);
    perror(argv[4]);
    return 127;
}

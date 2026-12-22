// sysr: rounds of one system call in one process, each beside a reference loop (docs/process-start-performance.md,
// The memory64 kernel's system calls). Built static for the aarch64 guest (build.sh).
//   sysr MODE ITERATIONS ROUNDS      prints "MODE t1/r1 t2/r2 ..."
// t: ns for an iteration of the mode in that round. r: ns for an iteration of the reference loop, the mean of a run
// before the round and one after it.
//
// The host's CPU does not run at one speed: on the virtual machines at hand it is a quarter faster for some
// seconds now and then, and what the host's other tenants do takes its caches and the other hardware thread of
// its core, by which a system call takes up to twice as long for seconds. Both show in the reference loop, which
// is the guest's own work and no system call: four chains that do not wait for each other, loads from 256 KiB and
// a branch that depends on the data, so that the host's CPU is as busy with it as with a kernel's code. abr.py
// keeps the rounds whose loop ran at the usual speed and takes each as a multiple of its loop.
//
// The modes are osb's that are one system call (or a few), without what osb does around them: a process is
// started once, not once for every measurement, since a process is a new address space and new pages.
#define _GNU_SOURCE
#include <fcntl.h>
#include <sched.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

static uint64_t now_ns(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (uint64_t)ts.tv_sec * 1000000000ull + (uint64_t)ts.tv_nsec;
}

static void on_signal(int number)
{
    (void)number;
}

static uint32_t table[65536];
static volatile uint64_t sink;

// The reference loop: ns for an iteration
static double reference(void)
{
    static int filled;
    if (!filled) {
        uint32_t x = 12345;
        for (int i = 0; i < 65536; i++) {
            x = x * 1664525u + 1013904223u;
            table[i] = x;
        }
        filled = 1;
    }
    uint64_t a = 1, b = 2, c = 3, d = 4;
    const long n = 300000;
    uint64_t start = now_ns();
    for (long i = 0; i < n; i++) {
        a += table[(a >> 5) & 65535] + i;
        b ^= table[(b + i * 7) & 65535] + (b >> 3);
        c += table[(c ^ i) & 65535];
        d = d * 31 + table[(i * 13) & 65535];
        if ((a ^ c) & 32) b += d; else d ^= a;
    }
    sink = a + b + c + d;
    return (double)(now_ns() - start) / n;
}

int main(int argc, char **argv)
{
    if (argc < 4) {
        fprintf(stderr, "usage: sysr MODE ITERATIONS ROUNDS\n");
        return 2;
    }
    const char *mode = argv[1];
    long n = atol(argv[2]);
    int rounds = atoi(argv[3]);
    int zero = open("/dev/zero", O_RDONLY), null = open("/dev/null", O_WRONLY);
    int self[2];
    char byte = 1;
    struct stat st;
    if (zero < 0 || null < 0 || pipe(self)) return 1;
    signal(SIGUSR1, on_signal);
    pid_t me = getpid();

    printf("%s", mode);
    for (int r = 0; r < rounds; r++) {
        double before = reference();
        uint64_t start = now_ns();
        if (!strcmp(mode, "getppid")) {
            for (long i = 0; i < n; i++) syscall(SYS_getppid);
        } else if (!strcmp(mode, "read")) {
            for (long i = 0; i < n; i++) if (read(zero, &byte, 1) != 1) return 1;
        } else if (!strcmp(mode, "write")) {
            for (long i = 0; i < n; i++) if (write(null, &byte, 1) != 1) return 1;
        } else if (!strcmp(mode, "stat")) {
            for (long i = 0; i < n; i++) if (stat("/etc/passwd", &st)) return 1;
        } else if (!strcmp(mode, "open")) {
            for (long i = 0; i < n; i++) close(open("/etc/passwd", O_RDONLY));
        } else if (!strcmp(mode, "yield")) {
            for (long i = 0; i < n; i++) sched_yield();
        } else if (!strcmp(mode, "mmap")) {
            for (long i = 0; i < n; i++) {
                void *p = mmap(0, 65536, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
                munmap(p, 65536);
            }
        } else if (!strcmp(mode, "selfpipe")) {
            for (long i = 0; i < n; i++) if (write(self[1], &byte, 1) != 1 || read(self[0], &byte, 1) != 1) return 1;
        } else if (!strcmp(mode, "signal")) {
            for (long i = 0; i < n; i++) kill(me, SIGUSR1);
        } else if (!strcmp(mode, "fault")) {
            // A page's first write, n pages
            char *p = mmap(0, n * 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
            for (long i = 0; i < n; i++) p[i * 4096] = 1;
            munmap(p, n * 4096);
        } else if (!strcmp(mode, "fork")) {
            for (long i = 0; i < n; i++) {
                pid_t child = fork();
                if (child == 0) _exit(0);
                int status;
                waitpid(child, &status, 0);
            }
        } else if (!strcmp(mode, "pipe")) {
            // A byte to another process and back
            int to[2], from[2];
            if (pipe(to) || pipe(from)) return 1;
            pid_t child = fork();
            if (child == 0) {
                close(to[1]);
                close(from[0]);
                while (read(to[0], &byte, 1) == 1 && write(from[1], &byte, 1) == 1) { }
                _exit(0);
            }
            for (long i = 0; i < n; i++) if (write(to[1], &byte, 1) != 1 || read(from[0], &byte, 1) != 1) return 1;
            close(to[1]);
            int status;
            waitpid(child, &status, 0);
            close(to[0]);
            close(from[0]);
            close(from[1]);
        } else {
            fprintf(stderr, "sysr: no mode %s\n", mode);
            return 2;
        }
        double t = (double)(now_ns() - start) / n;
        printf(" %.1f/%.3f", t, (before + reference()) / 2);
    }
    printf("\n");
    return 0;
}

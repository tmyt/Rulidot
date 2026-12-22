/* bt: times a command in the guest and prints the line the benchmark runner reads (docs/benchmarks.md, The guest's
 * side). Freestanding (no libc), so that it runs in every image and in the base shell, whose date has seconds alone.
 *
 *   bt [-n] NAME COMMAND [ARGS...]
 *
 * Runs COMMAND (found on PATH if it has no slash) with its standard output and error going to a pipe that bt reads,
 * and prints
 *
 *   @@ NAME rc=R ms=T DIGEST
 *
 * T is the time from before the command's start to after its end by CLOCK_MONOTONIC, in milliseconds with three
 * decimals; R its exit status (128 + the signal, if a signal ended it); DIGEST the first 32 bits of an FNV-1a hash of
 * everything it printed, in hex, which every subject of a comparison must agree on. With -n no digest is printed (for
 * a command that prints times of its own). When R is not 0, the last lines it printed follow, each after "## ".
 * bt's own exit status is the command's. */
typedef unsigned long u64; typedef long s64; typedef unsigned int u32; typedef unsigned char u8;
typedef unsigned long size_t;

#if defined(__aarch64__)
static inline long sys6(long n, long a, long b, long c, long d, long e, long f) {
	register long x8 __asm__("x8") = n, x0 __asm__("x0") = a, x1 __asm__("x1") = b, x2 __asm__("x2") = c;
	register long x3 __asm__("x3") = d, x4 __asm__("x4") = e, x5 __asm__("x5") = f;
	__asm__ volatile("svc #0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5) : "memory");
	return x0;
}
enum { SYS_read = 63, SYS_write = 64, SYS_close = 57, SYS_pipe2 = 59, SYS_dup3 = 24, SYS_clone = 220,
	SYS_execve = 221, SYS_wait4 = 260, SYS_exit = 93, SYS_clock_gettime = 113 };
__asm__(".globl _start\n_start:\n mov x29, #0\n mov x0, sp\n bl kmain\n mov x8, #93\n svc #0\n");
#else
static inline long sys6(long n, long a, long b, long c, long d, long e, long f) {
	long r;
	register long r10 __asm__("r10") = d, r8 __asm__("r8") = e, r9 __asm__("r9") = f;
	__asm__ volatile("syscall" : "=a"(r) : "a"(n), "D"(a), "S"(b), "d"(c), "r"(r10), "r"(r8), "r"(r9) : "rcx", "r11", "memory");
	return r;
}
enum { SYS_read = 0, SYS_write = 1, SYS_close = 3, SYS_pipe2 = 293, SYS_dup3 = 292, SYS_clone = 56,
	SYS_execve = 59, SYS_wait4 = 61, SYS_exit = 60, SYS_clock_gettime = 228 };
__asm__(".globl _start\n_start:\n xor %ebp, %ebp\n mov %rsp, %rdi\n and $-16, %rsp\n call kmain\n mov %eax, %edi\n mov $60, %eax\n syscall\n");
#endif
#define sys1(n, a) sys6(n, a, 0, 0, 0, 0, 0)
#define sys3(n, a, b, c) sys6(n, a, b, c, 0, 0, 0)
#define SIGCHLD 17
#define EINTR 4

void *memset(void *d, int c, size_t n) { u8 *p = d; while (n--) *p++ = (u8)c; return d; }
void *memcpy(void *d, const void *s, size_t n) { u8 *p = d; const u8 *q = s; while (n--) *p++ = *q++; return d; }
static size_t slen(const char *s) { size_t n = 0; while (s[n]) n++; return n; }
static int has(const char *s, char c) { for (; *s; s++) if (*s == c) return 1; return 0; }
static int starts(const char *s, const char *p) { while (*p) if (*s++ != *p++) return 0; return 1; }

static char out[512]; static size_t outn;
static void flush(void) { size_t o = 0; while (o < outn) { long w = sys3(SYS_write, 1, (long)(out + o), (long)(outn - o)); if (w <= 0) break; o += (size_t)w; } outn = 0; }
static void put(const char *s, size_t n) { while (n--) { if (outn == sizeof out) flush(); out[outn++] = *s++; } }
static void puts_(const char *s) { put(s, slen(s)); }
static void putd(u64 v, int width) { char b[24]; int i = 23; b[i] = 0; do { b[--i] = (char)('0' + v % 10); v /= 10; } while (v || 23 - i < width); puts_(b + i); }
static void putx32(u32 v) { char b[9]; for (int i = 7; i >= 0; i--) { b[i] = "0123456789abcdef"[v & 15]; v >>= 4; } b[8] = 0; puts_(b); }
static void err(const char *s) { sys3(SYS_write, 2, (long)s, (long)slen(s)); }
static u64 now_ns(void) { u64 ts[2]; sys3(SYS_clock_gettime, 1, (long)ts, 0); return ts[0] * 1000000000ul + ts[1]; }

/* The child: the pipe as its standard output and error, then the command, by PATH if its name has no slash */
static void child(int w, char **argv, char **envp) {
	sys3(SYS_dup3, w, 1, 0); sys3(SYS_dup3, w, 2, 0); if (w > 2) sys1(SYS_close, w);
	const char *name = argv[0];
	if (has(name, '/')) sys3(SYS_execve, (long)name, (long)argv, (long)envp);
	else {
		const char *path = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
		for (char **e = envp; *e; e++) if (starts(*e, "PATH=")) { path = *e + 5; break; }
		static char full[4096]; size_t n = slen(name);
		while (*path) {
			size_t d = 0; while (path[d] && path[d] != ':') d++;
			if (d + 1 + n < sizeof full) {
				memcpy(full, path, d); full[d] = '/'; memcpy(full + d + 1, name, n); full[d + 1 + n] = 0;
				sys3(SYS_execve, (long)full, (long)argv, (long)envp);
			}
			path += d; if (*path == ':') path++;
		}
	}
	err("bt: cannot run "); err(name); err("\n");
	sys1(SYS_exit, 127);
}

/* The last bytes the command printed, for its failure */
static char tail[2048]; static u64 tailn;

int kmain(long *sp) {
	long argc = sp[0]; char **argv = (char **)(sp + 1); char **envp = argv + argc + 1;
	int digest = 1, a = 1;
	if (a < argc && argv[a][0] == '-' && argv[a][1] == 'n' && !argv[a][2]) { digest = 0; a++; }
	if (argc - a < 2) { err("usage: bt [-n] NAME COMMAND [ARGS...]\n"); return 2; }
	const char *name = argv[a];
	int fds[2];
	if (sys3(SYS_pipe2, (long)fds, 02000000 /* O_CLOEXEC */, 0) < 0) { err("bt: pipe2 failed\n"); return 125; }
	u64 t0 = now_ns();
	long pid = sys6(SYS_clone, SIGCHLD, 0, 0, 0, 0, 0);
	if (pid < 0) { err("bt: clone failed\n"); return 125; }
	if (pid == 0) child(fds[1], argv + a + 1, envp);
	sys1(SYS_close, fds[1]);
	u32 h = 2166136261u; static u8 buf[65536];
	for (;;) {
		long n = sys3(SYS_read, fds[0], (long)buf, sizeof buf);
		if (n == -EINTR) continue;
		if (n <= 0) break;
		for (long i = 0; i < n; i++) { h = (h ^ buf[i]) * 16777619u; tail[tailn++ % sizeof tail] = (char)buf[i]; }
	}
	int status = 0; long r;
	do r = sys6(SYS_wait4, pid, (long)&status, 0, 0, 0, 0); while (r == -EINTR);
	u64 t = now_ns() - t0;
	int rc = (status & 0x7f) == 0 ? (status >> 8) & 0xff : 128 + (status & 0x7f);
	puts_("@@ "); puts_(name); puts_(" rc="); putd((u64)rc, 1);
	puts_(" ms="); putd(t / 1000000, 1); puts_("."); putd(t / 1000 % 1000, 3);
	if (digest) { puts_(" "); putx32(h); }
	puts_("\n");
	if (rc != 0) {
		/* the last ten lines, or what of them is left in the ring */
		u64 end = tailn, start = tailn > sizeof tail ? tailn - sizeof tail : 0, s = end; int lines = 0;
		if (s > start && tail[(s - 1) % sizeof tail] == '\n') s--;
		while (s > start) { if (tail[(s - 1) % sizeof tail] == '\n' && ++lines == 10) break; s--; }
		int bol = 1;
		for (u64 i = s; i < end; i++) {
			char c = tail[i % sizeof tail];
			if (bol) { puts_("## "); bol = 0; }
			put(&c, 1);
			if (c == '\n') bol = 1;
		}
		if (!bol) puts_("\n");
	}
	flush();
	return rc;
}

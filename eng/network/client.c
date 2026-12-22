// AArch64 Linux guest. No libc, disk, shell pipeline or per-block host command.
static unsigned char buffer[65536];
static const unsigned char address[16] = { 2, 0, 0x1f, 0x90, 198, 51, 100, 1 };

static long call(long nr, long a, long b, long c)
{
	register long x8 asm("x8") = nr;
	register long x0 asm("x0") = a;
	register long x1 asm("x1") = b;
	register long x2 asm("x2") = c;
	asm volatile("svc 0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2) : "memory");
	return x0;
}

static int transfer(char **args)
{
	int write = args[1][0] == 't', check = args[1][0] == 'c';
	long size = 0, done = 0;
	for (char *p = args[2]; *p; ++p)
		size = 10 * size + (*p - '0');
	if (write)
		for (long i = 0; i < sizeof(buffer); ++i)
			buffer[i] = (unsigned char)(i ^ (i >> 8));
	long fd = call(198, 2, 1, 0); // socket(AF_INET, SOCK_STREAM, 0)
	if (fd < 0) return 1;
	if (call(203, fd, (long)address, sizeof(address))) return 2;
	while (done < size) {
		long offset = write ? done % sizeof(buffer) : 0;
		long n = sizeof(buffer) - offset;
		if (n > size - done) n = size - done;
		long r = call(write ? 64 : 63, fd, (long)(buffer + offset), n);
		if (r <= 0) return 3;
		if (check)
			for (long i = 0; i < r; ++i)
				if (buffer[i] != (unsigned char)((done+i) ^ ((done+i) >> 8))) return 4;
		done += r;
	}
	if (write && call(210, fd, 1, 0)) return 5; // shutdown(SHUT_WR)
	if (call(63, fd, (long)buffer, 1) != 0) return 6; // peer FIN
	return 0;
}

__attribute__((used)) static void run(long *sp)
{
	call(93, transfer((char **)(sp + 1)), 0, 0);
}

__asm__(".globl _start\n_start:\n mov x0, sp\n b run\n");

// Vector loops of the runtime's JIT (Vector128: AdvSIMD in the guest), the library's vectorized code (IndexOf,
// SequenceEqual, Base64, UTF-8) and its cryptography (AES-GCM and SHA-256 by OpenSSL, with the CPU's AES and SHA-2
// instructions where the guest's CPU has them). Each kernel runs twice: the first (with the JIT's compilation in it)
// as first.NAME, the second as NAME, in the lines the benchmark runner reads (eng/bench/guest/lib.sh).
using System.Diagnostics;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using System.Text;

const int Floats = 1 << 22;
var a = new float[Floats];
var b = new float[Floats];
for (int i = 0; i < Floats; i++) { a[i] = (i % 1000) * 0.001f; b[i] = ((i * 7) % 1000) * 0.001f; }
var bytes = new byte[64 << 20];
new Random(12345).NextBytes(bytes);
bytes[^1] = 0;
for (int i = 0; i < bytes.Length - 1; i++) if (bytes[i] == 0) bytes[i] = 1;
var copy = (byte[])bytes.Clone();
string text = string.Concat(Enumerable.Repeat("Rulidot ベンチマーク: AArch64 on .NET — ", 200_000));

var kernels = new (string Name, Func<long> Run)[]
{
    ("vector.sum", () => { float s = 0; for (int r = 0; r < 20; r++) s += Sum(a); return (long)s; }),
    ("vector.dot", () => { float s = 0; for (int r = 0; r < 20; r++) s += Dot(a, b); return (long)s; }),
    ("span.indexof", () => { long s = 0; for (int r = 0; r < 10; r++) s += bytes.AsSpan().IndexOf((byte)0); return s; }),
    ("span.equal", () => { long s = 0; for (int r = 0; r < 10; r++) s += bytes.AsSpan().SequenceEqual(copy) ? 1 : 0; return s; }),
    ("base64", () => { long s = 0; for (int r = 0; r < 3; r++) { string e = Convert.ToBase64String(bytes.AsSpan(0, 16 << 20)); s += Convert.FromBase64String(e).Length; } return s; }),
    ("utf8", () => { long s = 0; for (int r = 0; r < 5; r++) { byte[] u = Encoding.UTF8.GetBytes(text); s += Encoding.UTF8.GetString(u).Length; } return s; }),
    ("aes-gcm", () =>
    {
        using var aes = new AesGcm(new byte[32], 16);
        var cipher = new byte[16 << 20];
        var tag = new byte[16];
        long s = 0;
        for (int r = 0; r < 4; r++) { aes.Encrypt(new byte[12] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)r }, bytes.AsSpan(0, cipher.Length), cipher, tag); s += tag[0] + cipher[^1]; }
        return s;
    }),
    ("sha256", () => { long s = 0; for (int r = 0; r < 2; r++) s += SHA256.HashData(bytes)[0]; return s; }),
};

foreach (string pass in new[] { "first.", "" })
    foreach (var (name, run) in kernels)
    {
        var clock = Stopwatch.StartNew();
        long result = run();
        clock.Stop();
        Console.WriteLine($"@@ {pass}{name} rc=0 ms={clock.Elapsed.TotalMilliseconds:F3} {(uint)result:x8}");
    }

static float Sum(float[] v)
{
    var acc = Vector128<float>.Zero;
    int i = 0;
    for (; i + 4 <= v.Length; i += 4) acc += Vector128.Create(v, i);
    float s = Vector128.Sum(acc);
    for (; i < v.Length; i++) s += v[i];
    return s;
}

static float Dot(float[] x, float[] y)
{
    var acc = Vector128<float>.Zero;
    int i = 0;
    for (; i + 4 <= x.Length; i += 4) acc = Vector128.FusedMultiplyAdd(Vector128.Create(x, i), Vector128.Create(y, i), acc);
    float s = Vector128.Sum(acc);
    for (; i < x.Length; i++) s += x[i] * y[i];
    return s;
}

using System;
using System.Numerics;
using System.Security.Cryptography;

namespace OConnect.Core.Net;

/// <summary>
/// 纯托管的 P-256（secp256r1）：只需要「临时密钥对生成」和「ECDH」，所以自己算。
///
/// 为什么不用 <see cref="ECDiffieHellman"/>：实测在真实连接里抛
/// <c>PlatformNotSupportedException: The specified curve 'nistP256' or its parameters are not valid for this platform</c>。
/// 原因是我们当时把 ClientInit 里的 64B **承诺值（SHA-512）** 当成了公钥喂进去，
/// 坐标根本不在曲线上，CNG 于是报「曲线参数无效」——错误信息误导性极强。
/// 换成托管实现后：公钥先校验是否在曲线上，失败能明确报出来，也不会受平台/沙箱影响。
/// </summary>
public static class P256
{
    public static readonly BigInteger P = FromHex("FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF");
    public static readonly BigInteger A = P - 3;
    public static readonly BigInteger B = FromHex("5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B");
    public static readonly BigInteger N = FromHex("FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551");
    public static readonly Point G = new(
        FromHex("6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296"),
        FromHex("4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5"));

    public const int CoordinateSize = 32;

    /// <summary>椭圆曲线点（仿射坐标）。</summary>
    public readonly record struct Point(BigInteger X, BigInteger Y);

    public static BigInteger FromHex(string hex)
    {
        var bytes = Convert.FromHexString(hex);
        return new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
    }

    /// <summary>大整数 -> 32B 大端（坐标定长）。</summary>
    public static byte[] ToBytes(BigInteger value)
    {
        var raw = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (raw.Length == CoordinateSize)
        {
            return raw;
        }

        var result = new byte[CoordinateSize];
        if (raw.Length > CoordinateSize)
        {
            Buffer.BlockCopy(raw, raw.Length - CoordinateSize, result, 0, CoordinateSize);
        }
        else
        {
            Buffer.BlockCopy(raw, 0, result, CoordinateSize - raw.Length, raw.Length);
        }

        return result;
    }

    public static BigInteger ToInt(ReadOnlySpan<byte> bytes)
    {
        return new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
    }

    /// <summary>
    /// 把线上传来的坐标规范化成 32B：抓包里 X 是 32B、Y 是 33B（带 DER 前导 0），
    /// 有的实现里 X 也可能带前导 0，所以统一「去前导零 + 补齐 32B」。
    /// </summary>
    public static bool TryNormalizeCoordinate(ReadOnlySpan<byte> raw, out byte[] coordinate)
    {
        coordinate = Array.Empty<byte>();
        var start = 0;
        while (start < raw.Length - 1 && raw[start] == 0)
        {
            start++;
        }

        var significant = raw[start..];
        if (significant.Length > CoordinateSize)
        {
            return false;
        }

        var result = new byte[CoordinateSize];
        Buffer.BlockCopy(significant.ToArray(), 0, result, CoordinateSize - significant.Length, significant.Length);
        coordinate = result;
        return true;
    }

    public static bool IsOnCurve(Point point)
    {
        if (point.X.Sign < 0 || point.X >= P || point.Y.Sign < 0 || point.Y >= P)
        {
            return false;
        }

        var left = Mod(point.Y * point.Y);
        var right = Mod(point.X * point.X * point.X + A * point.X + B);
        return left == right;
    }

    private static BigInteger Mod(BigInteger value)
    {
        var r = value % P;
        return r.Sign < 0 ? r + P : r;
    }

    private static BigInteger Inverse(BigInteger value, BigInteger modulus)
    {
        var v = value % modulus;
        if (v.Sign < 0)
        {
            v += modulus;
        }

        return BigInteger.ModPow(v, modulus - 2, modulus);
    }

    /// <summary>点加（无穷远点用 null 表示）。</summary>
    public static Point? Add(Point? p1, Point? p2)
    {
        if (p1 is null)
        {
            return p2;
        }

        if (p2 is null)
        {
            return p1;
        }

        var (x1, y1) = p1.Value;
        var (x2, y2) = p2.Value;

        if (x1 == x2)
        {
            if (Mod(y1 + y2) == 0)
            {
                return null; // P + (-P) = 无穷远
            }

            return Double(p1.Value);
        }

        var lambda = Mod(Mod(y2 - y1) * Inverse(x2 - x1, P));
        var x3 = Mod(lambda * lambda - x1 - x2);
        var y3 = Mod(lambda * (x1 - x3) - y1);
        return new Point(x3, y3);
    }

    public static Point Double(Point p)
    {
        var (x, y) = p;
        if (y.IsZero)
        {
            return p; // 调用方不会拿无穷远点double；y=0 时结果是无穷远，这里退回原点避免异常
        }

        var lambda = Mod(Mod(3 * x * x + A) * Inverse(2 * y, P));
        var x3 = Mod(lambda * lambda - 2 * x);
        var y3 = Mod(lambda * (x - x3) - y);
        return new Point(x3, y3);
    }

    /// <summary>标量乘（double-and-add，未做常数时间优化——这里只处理一次性的临时密钥）。</summary>
    public static Point? Multiply(BigInteger k, Point point)
    {
        k %= N;
        if (k.Sign <= 0)
        {
            return null;
        }

        Point? result = null;
        Point? addend = point;

        while (k > 0)
        {
            if (!k.IsEven)
            {
                result = Add(result, addend);
            }

            addend = addend is null ? null : Double(addend.Value);
            k >>= 1;
        }

        return result;
    }

    /// <summary>生成临时密钥对：D 是 32B 私钥，Q 是公钥点。</summary>
    public static (byte[] D, Point Q) GenerateKeyPair()
    {
        while (true)
        {
            var d = new byte[CoordinateSize];
            RandomNumberGenerator.Fill(d);
            var k = ToInt(d);
            if (k.Sign <= 0 || k >= N)
            {
                continue;
            }

            var q = Multiply(k, G);
            if (q is null)
            {
                continue;
            }

            return (d, q.Value);
        }
    }

    /// <summary>ECDH：返回共享点的 X 坐标（32B 大端），也就是各实现里通常当 ikm 的那个值。</summary>
    public static bool TryDeriveShared(ReadOnlySpan<byte> privateKey, Point peerPublic, out byte[] sharedX)
    {
        sharedX = Array.Empty<byte>();
        if (!IsOnCurve(peerPublic))
        {
            return false;
        }

        var d = ToInt(privateKey);
        if (d.Sign <= 0 || d >= N)
        {
            return false;
        }

        var shared = Multiply(d, peerPublic);
        if (shared is null)
        {
            return false;
        }

        sharedX = ToBytes(shared.Value.X);
        return true;
    }
}

namespace OConnect.Core.Media;

/// <summary>
/// 解码好的位图：**RGB24**（每像素 3 字节），行跨度可能大于 <see cref="Width"/> * 3，
/// 逐行拷贝时要用 <see cref="Stride"/> 而不是 Width*3。
/// </summary>
public sealed class DecodedImage
{
    public DecodedImage(int width, int height, int stride, byte[] rgb)
    {
        Width = width;
        Height = height;
        Stride = stride;
        Rgb = rgb;
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>一行实际占多少字节（libheif 会按它的对齐要求分配，通常 &gt;= Width*3）。</summary>
    public int Stride { get; }

    public byte[] Rgb { get; }

    public override string ToString() => $"{Width}x{Height} (stride {Stride}, {Rgb.Length} B)";
}

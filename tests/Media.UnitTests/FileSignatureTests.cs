using Media.Application;
using Xunit;

public class FileSignatureTests
{
    [Fact] public void DetectsPng() { using var s = new MemoryStream(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }); Assert.Equal("image/png", FileSignature.Detect(s)?.mime); }
    [Fact] public void RejectsExtensionOnly() { using var s = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("not an image")); Assert.Null(FileSignature.Detect(s)); }
    [Theory, InlineData("heic"), InlineData("heix"), InlineData("mif1")]
    public void Identifies_unsupported_heic_and_avif_brands(string brand)
    {
        using var content = new MemoryStream(new byte[] { 0, 0, 0, 24 }.Concat(System.Text.Encoding.ASCII.GetBytes("ftyp" + brand + "\0\0\0\0")).ToArray());
        Assert.True(FileSignature.IsUnsupportedHeicOrAvif(content));
        Assert.Null(FileSignature.Detect(content));
    }
    [Theory, InlineData("avif"), InlineData("avis")]
    public void Detects_avif_brands(string brand)
    {
        using var content = new MemoryStream(new byte[] { 0, 0, 0, 24 }.Concat(System.Text.Encoding.ASCII.GetBytes("ftyp" + brand + "\0\0\0\0")).ToArray());
        Assert.False(FileSignature.IsUnsupportedHeicOrAvif(content));
        Assert.Equal("image/avif", FileSignature.Detect(content)?.mime);
    }
    [Fact] public void Mp4_positive_control_is_not_misidentified_as_heic_or_avif()
    {
        using var content = new MemoryStream(new byte[] { 0, 0, 0, 24 }.Concat(System.Text.Encoding.ASCII.GetBytes("ftypisom\0\0\0\0")).ToArray());
        Assert.False(FileSignature.IsUnsupportedHeicOrAvif(content));
        Assert.Equal("video/mp4", FileSignature.Detect(content)?.mime);
    }
}

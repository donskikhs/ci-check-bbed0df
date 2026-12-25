using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.Core.Tests;

public class ArtworkSeedTests
{
    [Fact]
    public void SeedIsAlbumPlusAlbumArtistLikeMac()
    {
        Assert.Equal("", ArtworkSeed.For(null));
        Assert.Equal("ЗимаМот", ArtworkSeed.For(new Track { FilePath = "a", Title = "t", Format = "MP3", Album = "Зима", AlbumArtist = "Мот", Artist = "X" }));
        Assert.Equal("ЗимаX", ArtworkSeed.For(new Track { FilePath = "a", Title = "t", Format = "MP3", Album = "Зима", Artist = "X" }));
    }

    [Fact]
    public void ColorsAreStableAndDifferPerAlbum()
    {
        // FNV-1a 64 — эталон: пустая строка даёт смещение, «a» — известное значение.
        Assert.Equal(0xcbf29ce484222325UL, ArtworkSeed.StableHash(""));
        Assert.Equal(0xaf63dc4c8601ec8cUL, ArtworkSeed.StableHash("a"));
        Assert.Equal(ArtworkSeed.Colors("Альбом 1Мот"), ArtworkSeed.Colors("Альбом 1Мот"));
        Assert.NotEqual(ArtworkSeed.Colors("Альбом 1Мот"), ArtworkSeed.Colors("Альбом 2Мот"));
        Assert.Equal((0x525252u, 0x2E2E2Eu), ArtworkSeed.Colors(""));
        var (top, bottom) = ArtworkSeed.Colors("Альбом 1Мот");
        Assert.True(Brightness(top) > Brightness(bottom), "верх светлее низа, как на Mac");
    }

    [Fact]
    public void HsbMatchesKnownColors()
    {
        Assert.Equal(0xFF0000u, ArtworkSeed.Hsb(0, 1, 1));
        Assert.Equal(0x00FF00u, ArtworkSeed.Hsb(1.0 / 3, 1, 1));
        Assert.Equal(0x0000FFu, ArtworkSeed.Hsb(2.0 / 3, 1, 1));
        Assert.Equal(0xFFFFFFu, ArtworkSeed.Hsb(0.5, 0, 1));
    }

    private static uint Brightness(uint rgb) => Math.Max(rgb >> 16 & 0xFF, Math.Max(rgb >> 8 & 0xFF, rgb & 0xFF));
}

namespace Donskikh.Audio.Tests;

/// <summary>Пара каналов многоканальной карты: стерео — ровно в выбранные каналы, остальные — тишина.</summary>
public sealed class ChannelPairTests
{
    [Theory]
    [InlineData(4, 1, 2)]
    [InlineData(8, 2, 4)]
    [InlineData(8, 3, 6)]
    [InlineData(6, 5, 4)] // пары нет — последняя доступная
    public void StereoGoesToChosenPair(int channels, int pair, int expectedLeft)
    {
        const int frames = 64;
        var buffer = new float[frames * channels];
        Array.Fill(buffer, 9f); // мусор в буфере должен стереться
        var scratch = Array.Empty<float>();
        AudioOutput.Route(buffer, channels, pair, ref scratch, stereo =>
        {
            for (var f = 0; f < stereo.Length / 2; f++) { stereo[f * 2] = 0.25f; stereo[f * 2 + 1] = -0.5f; }
        });
        for (var f = 0; f < frames; f++)
            for (var c = 0; c < channels; c++)
            {
                var expected = c == expectedLeft ? 0.25f : c == expectedLeft + 1 ? -0.5f : 0f;
                Assert.Equal(expected, buffer[f * channels + c]);
            }
    }
}

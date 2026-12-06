using Hibiki.Audio.Analysis;

namespace Hibiki.Audio.Tests;

public class AudioTapBufferTests
{
    private readonly AudioTapBuffer _buffer = new(TestAudio.Stereo, 4, capacity: 3);
    private readonly float[] _received = new float[8];

    private void Write(int number, int frames = 4) =>
        _buffer.Write(TestAudio.Filled(frames * 2, number), TestAudio.Context(frames, position: number));

    private (long Position, int Samples, float Value)? Read() =>
        _buffer.TryRead(_received, out var count, out var context) ? (context.FramePosition, count, _received[0]) : null;

    [Fact]
    public void Blocks_arrive_in_order_with_their_context_across_many_wraps()
    {
        for (var i = 0; i < 20; i++)
        {
            Write(i, frames: 1 + i % 4);

            Assert.Equal((i, (1 + i % 4) * 2, i), Read());
        }

        Assert.Null(Read());
        Assert.Equal(0, _buffer.DroppedBlocks);
    }

    [Fact]
    public void A_full_buffer_drops_new_blocks_and_counts_them()
    {
        for (var i = 0; i < 5; i++)
            Write(i);

        Assert.Equal(2, _buffer.DroppedBlocks);
        Assert.Equal(0, Read()?.Position);
        Assert.Equal(1, Read()?.Position);
        Assert.Equal(2, Read()?.Position);
        Assert.Null(Read());
    }

    [Fact]
    public void A_block_larger_than_the_buffer_was_made_for_is_refused() =>
        Assert.Throws<ArgumentException>(() => Write(0, frames: 5));

    [Fact]
    public void Reading_into_too_little_room_keeps_the_block()
    {
        Write(7);

        Assert.Throws<ArgumentException>(() => _buffer.TryRead(new float[2], out _, out _));

        Assert.Equal(7, Read()?.Position);
    }

    [Fact]
    public async Task A_reader_on_another_thread_only_ever_sees_whole_blocks_in_order()
    {
        const int blocks = 100_000;
        var buffer = new AudioTapBuffer(TestAudio.Stereo, 64, capacity: 8);
        var done = false;
        var reader = Task.Run(() =>
        {
            var samples = new float[128];
            long last = -1, torn = 0, received = 0;
            while (true)
            {
                var finished = Volatile.Read(ref done);
                if (!buffer.TryRead(samples, out var count, out var context))
                {
                    if (finished)
                        return (torn, received);

                    continue;
                }

                received++;
                if (context.FramePosition <= last || count != 128 || samples.Any(s => s != context.FramePosition))
                    torn++;

                last = context.FramePosition;
            }
        }, TestContext.Current.CancellationToken);

        var block = new float[128];
        for (var i = 0; i < blocks; i++)
        {
            Array.Fill(block, i);
            buffer.Write(block, TestAudio.Context(64, position: i));
        }

        Volatile.Write(ref done, true);
        var (torn, received) = await reader;

        Assert.Equal(0, torn);
        Assert.Equal(blocks, received + buffer.DroppedBlocks);
    }
}

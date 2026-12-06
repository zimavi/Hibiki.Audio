using Hibiki.Audio.Buffering;

namespace Hibiki.Audio.Tests;

public abstract class PcmRingBufferTests(bool native)
{
    private PcmRingBuffer New(int channels, int capacity) =>
        new(channels, capacity, native ? SampleStorage.Native : SampleStorage.Managed);

    /// <summary>Frames numbered from <paramref name="first"/>; each channel of a frame can be told apart.</summary>
    private static float[] Frames(long first, int count, int channels = 2) =>
        [.. Enumerable.Range(0, count * channels).Select(i => (float)((first + i / channels) * 10 + i % channels))];

    private static float[] Read(PcmRingBuffer ring, int frames, int channels = 2)
    {
        var destination = new float[frames * channels];
        return destination[..(ring.Read(destination) * channels)];
    }

    [Theory]
    [InlineData(1, 8, 3)]
    [InlineData(2, 8, 3)]
    [InlineData(2, 7, 7)]
    [InlineData(6, 5, 4)]
    public void Frames_come_out_whole_and_in_order_across_many_wraps(int channels, int capacity, int block)
    {
        var ring = New(channels, capacity);

        for (var i = 0; i < 50; i++)
        {
            Assert.Equal(block, ring.Write(Frames(i * block, block, channels)));

            Assert.Equal(Frames(i * block, block, channels), Read(ring, block, channels));
        }

        Assert.Equal((50L * block, 50L * block), (ring.WritePosition, ring.ReadPosition));
    }

    [Fact]
    public void A_full_buffer_takes_only_what_fits_so_the_writer_has_to_wait()
    {
        var ring = New(2, 4);

        Assert.Equal(3, ring.Write(Frames(0, 3)));
        Assert.Equal(1, ring.Write(Frames(3, 3)));
        Assert.Equal(0, ring.Write(Frames(4, 3)));
        Assert.Equal((0, 4), (ring.FreeFrames, ring.AvailableFrames));

        Assert.Equal(Frames(0, 2), Read(ring, 2));
        Assert.Equal(2, ring.Write(Frames(4, 3)));

        Assert.Equal(Frames(2, 4), Read(ring, 4));
    }

    [Fact]
    public void An_underrun_returns_what_there_is_and_leaves_the_rest_untouched()
    {
        var ring = New(2, 4);
        ring.Write(Frames(1, 1));
        var destination = TestAudio.Filled(8, -1);

        Assert.Equal(1, ring.Read(destination));

        Assert.Equal([.. Frames(1, 1), -1, -1, -1, -1, -1, -1], destination);
        Assert.Equal(0, ring.Read(destination));
    }

    [Fact]
    public void Skipping_discards_up_to_a_position_but_never_goes_back_or_past_what_was_written()
    {
        var ring = New(2, 4);
        ring.Write(Frames(0, 4));

        ring.SkipTo(3);
        Assert.Equal((3L, 3), (ring.ReadPosition, ring.FreeFrames));

        ring.SkipTo(1);
        Assert.Equal(3, ring.ReadPosition);

        ring.SkipTo(100);
        Assert.Equal((4L, 4, 0), (ring.ReadPosition, ring.FreeFrames, ring.AvailableFrames));

        ring.Write(Frames(4, 2));
        Assert.Equal(Frames(4, 2), Read(ring, 4));
    }

    [Fact]
    public void Part_of_a_frame_is_refused()
    {
        var ring = New(2, 4);

        Assert.Throws<ArgumentException>(() => ring.Write(new float[3]));
        Assert.Throws<ArgumentException>(() => ring.Read(new float[3]));
    }

    [Fact]
    public void Moving_frames_allocates_nothing()
    {
        var ring = New(2, 700);
        var block = new float[1024];
        ring.Write(block);
        ring.Read(block);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            ring.Write(block);
            ring.Read(block);
            ring.SkipTo(ring.WritePosition);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public async Task A_writer_and_a_reader_on_two_threads_lose_and_repeat_nothing()
    {
        const int total = 500_000;
        var ring = New(2, 97);
        var cancellation = TestContext.Current.CancellationToken;
        var writer = Task.Run(() =>
        {
            var random = new Random(1);
            for (var next = 0; next < total;)
            {
                cancellation.ThrowIfCancellationRequested();
                var wanted = Math.Min(random.Next(1, 64), total - next);
                next += ring.Write(Frames(next, wanted));
            }
        }, cancellation);

        var reader = new Random(2);
        var wrong = 0;
        for (var next = 0; next < total;)
        {
            cancellation.ThrowIfCancellationRequested();
            var read = Read(ring, reader.Next(1, 64));
            if (!read.SequenceEqual(Frames(next, read.Length / 2)))
                wrong++;

            next += read.Length / 2;
        }

        await writer;

        Assert.Equal((0, 0), (wrong, ring.AvailableFrames));
    }
}

public class ManagedPcmRingBufferTests() : PcmRingBufferTests(false)
{
    [Fact]
    public void Managed_storage_reports_itself_and_survives_dispose_being_a_no_op_for_memory()
    {
        var ring = new PcmRingBuffer(2, 8);

        Assert.Equal(SampleStorage.Managed, ring.Storage);
        ring.Dispose();
        ring.Dispose();
        Assert.Throws<ObjectDisposedException>(() => ring.Write(new float[2]));
    }
}

public class NativePcmRingBufferTests() : PcmRingBufferTests(true)
{
    [Fact]
    public void Native_storage_starts_zeroed_and_reports_itself()
    {
        var ring = new PcmRingBuffer(2, 5, SampleStorage.Native);
        using var _ = ring;
        ring.Write(new float[2 * 5]);

        var read = new float[10];
        Array.Fill(read, 1);
        Assert.Equal(5, ring.Read(read));

        Assert.Equal(SampleStorage.Native, ring.Storage);
        Assert.All(read, sample => Assert.Equal(0f, sample));
    }

    [Fact]
    public void Disposing_twice_is_fine_and_every_data_call_afterwards_throws()
    {
        var ring = new PcmRingBuffer(2, 8, SampleStorage.Native);
        ring.Write(new float[4]);

        ring.Dispose();
        ring.Dispose();

        Assert.Throws<ObjectDisposedException>(() => ring.Write(new float[2]));
        Assert.Throws<ObjectDisposedException>(() => ring.Read(new float[2]));
        Assert.Throws<ObjectDisposedException>(() => ring.SkipTo(1));
        Assert.Equal(2, ring.AvailableFrames); // counters need no memory
    }

    [Fact]
    public void A_buffer_that_is_never_disposed_does_not_break_the_process_when_collected()
    {
        for (var i = 0; i < 50; i++)
            _ = new PcmRingBuffer(2, 4096, SampleStorage.Native);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    [Fact]
    public void Bad_arguments_are_refused_before_anything_is_allocated()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PcmRingBuffer(0, 8, SampleStorage.Native));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PcmRingBuffer(2, 0, SampleStorage.Native));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PcmRingBuffer(2, 8, (SampleStorage)7));
        Assert.Throws<OverflowException>(() => new PcmRingBuffer(2, int.MaxValue, SampleStorage.Native));
    }

    [Fact]
    public void The_samples_do_not_count_towards_the_managed_heap()
    {
        const int frames = 10_000_000; // 80 MB of samples
        GC.Collect();
        var before = GC.GetTotalMemory(forceFullCollection: true);

        using var native = new PcmRingBuffer(2, frames, SampleStorage.Native);
        var afterNative = GC.GetTotalMemory(forceFullCollection: false);

        using var managed = new PcmRingBuffer(2, frames, SampleStorage.Managed);
        var afterManaged = GC.GetTotalMemory(forceFullCollection: false);

        Assert.True(afterNative - before < 1_000_000, $"native grew the managed heap by {afterNative - before}");
        Assert.True(afterManaged - afterNative > 70_000_000, "managed storage should show on the heap");
    }
}

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using NodeRunner.App.Online;
using NodeRunner.Editor.Online;

namespace NodeRunner.Tests;

// Online transfers stay within their memory budget and can be stopped.
[Collection(nameof(NetworkCollection))]
public class OnlineBudgetTests : IDisposable
{
    private readonly string _online = Path.Combine(Path.GetTempPath(), "nr-budget-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_online, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // An endless stream of 1 MB edit messages, numbered.
    private sealed class Flood : Link
    {
        private const int Size = 1 << 20;
        private int _sent;
        private byte[] _frame = [];
        private int _at;

        public override string Address => "flood";

        private volatile bool _disposed;

        public override ValueTask ReadExactlyAsync(Memory<byte> buffer)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Flood));
            int done = 0;
            while (done < buffer.Length)
            {
                if (_at == _frame.Length)
                {
                    _frame = new byte[4 + 1 + Size];
                    BinaryPrimitives.WriteInt32LittleEndian(_frame, Size + 1);
                    _frame[4] = 4; // Edit
                    BinaryPrimitives.WriteInt32LittleEndian(_frame.AsSpan(5), _sent++);
                    _at = 0;
                }
                int n = Math.Min(buffer.Length - done, _frame.Length - _at);
                _frame.AsSpan(_at, n).CopyTo(buffer.Span[done..]);
                _at += n;
                done += n;
            }
            return ValueTask.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> data) => ValueTask.CompletedTask;
        public override ValueTask EndAsync() => ValueTask.CompletedTask;
        public override void Dispose() => _disposed = true;
    }

    [Fact]
    public void Messages_not_handled_yet_stop_the_reading_until_taken_and_stay_in_order()
    {
        var received = new ConcurrentQueue<byte[]>();
        using var connection = new Connection(new Flood(), 1, (_, _, data) => received.Enqueue(data), (_, _) => { });

        // Never taken (map loading): reading stops at the budget, about 64 messages of 1 MB.
        SpinWait.SpinUntil(() => received.Count > 64, TimeSpan.FromSeconds(10));
        Thread.Sleep(300);
        int stopped = received.Count;
        Assert.InRange(stopped, 64, 66);
        Assert.InRange(connection.Waiting, Connection.MaxWaiting, Connection.MaxWaiting + (2L << 20));

        // Handled: reading goes on, in order.
        var seen = new List<int>();
        while (seen.Count < 200 && SpinWait.SpinUntil(() => !received.IsEmpty, TimeSpan.FromSeconds(10)))
        {
            received.TryDequeue(out var data);
            seen.Add(BinaryPrimitives.ReadInt32LittleEndian(data));
            connection.Taken(data!.Length);
        }
        Assert.Equal(Enumerable.Range(0, 200), seen);
    }

    [Fact]
    public void Receiving_a_large_project_can_be_stopped_and_leaves_the_previous_copy()
    {
        string folder = Path.Combine(_online, "Projet");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "projet.json"), "{\"Name\":\"Projet\"}");

        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntry("projet.json").Open().Dispose();
            var block = new byte[1 << 20];
            new Random(2).NextBytes(block);
            for (int i = 0; i < 256; i++)
            {
                using var entry = zip.CreateEntry($"stream/{i}.ybn", CompressionLevel.NoCompression).Open();
                entry.Write(block);
            }
        }
        using var cancel = new CancellationTokenSource();
        var task = Task.Run(() => SnapshotFolders.Put(_online, "Projet", memory.ToArray(), 1L << 30, 1000, cancel: cancel.Token));
        // Stopped in the middle: once the first files are written.
        SpinWait.SpinUntil(() => Directory.Exists(_online) && Directory.EnumerateDirectories(_online, ".incoming-*")
            .Any(d => Directory.Exists(Path.Combine(d, "stream")) && Directory.EnumerateFiles(Path.Combine(d, "stream")).Skip(2).Any()), 10_000);
        cancel.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => task.GetAwaiter().GetResult());
        // The half-extracted folder may still be held a moment (antivirus): it goes at the next reception.
        Assert.DoesNotContain(Directory.EnumerateDirectories(_online).Select(Path.GetFileName), n => n!.StartsWith(".previous"));
        Assert.Equal(["projet.json"], Directory.EnumerateFiles(folder).Select(Path.GetFileName));
        Assert.False(Directory.Exists(Path.Combine(folder, "stream")));
    }
}

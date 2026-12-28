using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace DiskTools
{
    /// <summary>
    /// Copies stretches of one volume to the same places on another. One thread reads, one writes,
    /// so a slow disk on either side does not hold the other up more than it must.
    /// </summary>
    public static class BlockCopy
    {
        const int Chunk = 4 * 1024 * 1024;

        class Piece
        {
            public long Offset;
            public int Count;
            public byte[] Data;
        }

        /// <summary>Copy the stretches. Returns the bytes copied. Throws on the first read or write that fails.</summary>
        public static long Copy(Raw source, Raw target, List<Extent> extents, int unit, Status status, int percentFrom, int percentTo, Func<bool> stillGood)
        {
            long total = 0;
            foreach (Extent e in extents) { total += e.Count * unit; }
            long done = 0;
            Exception failure = null;
            BlockingCollection<Piece> queue = new BlockingCollection<Piece>(6);
            ConcurrentBag<byte[]> spare = new ConcurrentBag<byte[]>();

            Thread writer = new Thread(delegate()
            {
                try
                {
                    foreach (Piece piece in queue.GetConsumingEnumerable())
                    {
                        if (failure == null)
                        {
                            target.Write(piece.Offset, piece.Data, piece.Count);
                            Interlocked.Add(ref done, piece.Count);
                        }
                        spare.Add(piece.Data);
                    }
                }
                catch (Exception e)
                {
                    failure = e;
                    foreach (Piece ignored in queue.GetConsumingEnumerable()) { }
                }
            });
            writer.IsBackground = true;
            writer.Start();

            Stopwatch clock = Stopwatch.StartNew();
            long lastSaved = 0, lastChecked = 0;
            try
            {
                foreach (Extent e in extents)
                {
                    long offset = e.Start * unit, left = e.Count * unit;
                    while (left > 0)
                    {
                        if (failure != null) { throw failure; }
                        int count = (int)Math.Min(Chunk, left);
                        byte[] data;
                        if (!spare.TryTake(out data)) { data = new byte[Chunk]; }
                        source.Read(offset, data, count);
                        Piece piece = new Piece();
                        piece.Offset = offset;
                        piece.Count = count;
                        piece.Data = data;
                        queue.Add(piece);
                        offset += count;
                        left -= count;

                        long ms = clock.ElapsedMilliseconds;
                        if (ms - lastSaved >= 2000)
                        {
                            lastSaved = ms;
                            long copied = Interlocked.Read(ref done);
                            double seconds = Math.Max(1, ms / 1000.0);
                            double share = total > 0 ? Math.Min(1.0, (double)copied / total) : 0;
                            status.MbPerSecond = Math.Round(copied / 1000000.0 / seconds, 1);
                            status.Percent = percentFrom + (int)((percentTo - percentFrom) * share);
                            status.SecondsLeft = share > 0.01 ? (int)(seconds / share - seconds) : -1;
                            status.Save();
                        }
                        if (stillGood != null && ms - lastChecked >= 30000)
                        {
                            lastChecked = ms;
                            if (!stillGood()) { throw new InvalidOperationException("Windows threw the snapshot away part way through (its room filled up). Restart the PC and run the clone again."); }
                        }
                    }
                }
            }
            finally
            {
                queue.CompleteAdding();
                writer.Join();
            }
            if (failure != null) { throw failure; }
            status.Note(Text.Bytes(done) + " copied in " + (int)clock.Elapsed.TotalSeconds + " s (" + Math.Round(done / 1000000.0 / Math.Max(1, clock.Elapsed.TotalSeconds), 1) + " MB/s)");
            return done;
        }
    }
}

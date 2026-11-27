using System;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace InventoryTools
{
    public partial class PluginLogic
    {
        private readonly record struct DatfFrame(
            long Stamp,
            double GapMs,
            long AllocatedBytes,
            long GcPauseTicks,
            int Gen0,
            int Gen1,
            int Gen2);

        private readonly DatfFrame[] _datfFrames = new DatfFrame[4096];

        private int _datfWriteIndex;
        private int _datfFrameCount;

        private long _datfLastFrame;
        private long _datfLastAllocated;
        private long _datfLastGcPause;

        private int _datfLastGen0;
        private int _datfLastGen1;
        private int _datfLastGen2;

        private long _datfWindowStart;
        private long _datfWindowEnd;

        private int _datfEvents;
        private int _datfAdded;
        private int _datfRemoved;

        private void DatfBeginWindow(int added, int removed)
        {
            long now = Stopwatch.GetTimestamp();

            if (_datfWindowStart == 0)
            {
                _datfWindowStart = now;
                _datfEvents = 0;
                _datfAdded = 0;
                _datfRemoved = 0;
            }

            _datfWindowEnd = now + Stopwatch.Frequency * 3;

            _datfEvents++;
            _datfAdded += added;
            _datfRemoved += removed;

            _logger.LogInformation(
                $"[DATF-PERF] QuantityChange: " +
                $"AddedEntries={added}, RemovedEntries={removed}");
        }

        private void DatfSampleFrame()
        {
            long now = Stopwatch.GetTimestamp();
            long allocated = GC.GetTotalAllocatedBytes(false);
            long pause = GC.GetTotalPauseDuration().Ticks;

            int gen0 = GC.CollectionCount(0);
            int gen1 = GC.CollectionCount(1);
            int gen2 = GC.CollectionCount(2);

            if (_datfLastFrame != 0)
            {
                _datfFrames[_datfWriteIndex] = new DatfFrame(
                    now,
                    Stopwatch.GetElapsedTime(
                        _datfLastFrame, now).TotalMilliseconds,
                    Math.Max(0, allocated - _datfLastAllocated),
                    Math.Max(0, pause - _datfLastGcPause),
                    gen0 - _datfLastGen0,
                    gen1 - _datfLastGen1,
                    gen2 - _datfLastGen2);

                _datfWriteIndex =
                    (_datfWriteIndex + 1) % _datfFrames.Length;

                _datfFrameCount = Math.Min(
                    _datfFrameCount + 1, _datfFrames.Length);
            }

            _datfLastFrame = now;
            _datfLastAllocated = allocated;
            _datfLastGcPause = pause;
            _datfLastGen0 = gen0;
            _datfLastGen1 = gen1;
            _datfLastGen2 = gen2;

            if (_datfWindowStart != 0 && now >= _datfWindowEnd)
            {
                DatfReportWindow();
                _datfWindowStart = 0;
            }
        }

        private void DatfReportWindow()
        {
            long preStart =
                _datfWindowStart - Stopwatch.Frequency;

            int oldest =
                (_datfWriteIndex - _datfFrameCount +
                 _datfFrames.Length) % _datfFrames.Length;

            bool incomplete =
                _datfFrameCount == 0 ||
                _datfFrames[oldest].Stamp > preStart;

            _logger.LogInformation(
                $"[DATF-PERF] FrameWindow: Events={_datfEvents}, " +
                $"AddedEntries={_datfAdded}, " +
                $"RemovedEntries={_datfRemoved}, " +
                $"IncompletePreWindow={incomplete}");

            DatfReportRange(
                "PreChange", preStart, _datfWindowStart);

            DatfReportRange(
                "PostChange", _datfWindowStart, _datfWindowEnd);
        }

        private void DatfReportRange(
            string label, long from, long to)
        {
            int frames = 0;
            int slow16 = 0;
            int slow33 = 0;
            int slow50 = 0;
            int consecutive33 = 0;
            int maxConsecutive33 = 0;

            double totalMs = 0;
            double maxMs = 0;
            double maxOffset = 0;
            double slowExcess = 0;
            double lastSlowOffset = double.NaN;

            long allocations = 0;
            long gcTicks = 0;

            int gen0 = 0;
            int gen1 = 0;
            int gen2 = 0;

            int oldest =
                (_datfWriteIndex - _datfFrameCount +
                 _datfFrames.Length) % _datfFrames.Length;

            for (int i = 0; i < _datfFrameCount; i++)
            {
                var frame = _datfFrames[
                    (oldest + i) % _datfFrames.Length];

                if (frame.Stamp < from || frame.Stamp >= to)
                    continue;

                frames++;
                totalMs += frame.GapMs;

                double offset =
                    (frame.Stamp - _datfWindowStart) *
                    1000.0 / Stopwatch.Frequency;

                if (frame.GapMs > maxMs)
                {
                    maxMs = frame.GapMs;
                    maxOffset = offset;
                }

                if (frame.GapMs > 16.67)
                    slow16++;

                if (frame.GapMs > 33.33)
                {
                    slow33++;
                    consecutive33++;
                    lastSlowOffset = offset;

                    slowExcess += frame.GapMs - 33.33;

                    maxConsecutive33 = Math.Max(
                        maxConsecutive33, consecutive33);
                }
                else
                {
                    consecutive33 = 0;
                }

                if (frame.GapMs > 50)
                    slow50++;

                allocations += frame.AllocatedBytes;
                gcTicks += frame.GcPauseTicks;

                gen0 += frame.Gen0;
                gen1 += frame.Gen1;
                gen2 += frame.Gen2;
            }

            double average =
                frames > 0 ? totalMs / frames : 0;

            _logger.LogInformation(
                $"[DATF-PERF] FrameGap {label}: " +
                $"Frames={frames}, Avg={average:F2} ms, " +
                $"Max={maxMs:F2} ms, " +
                $"MaxOffset={maxOffset:F2} ms, " +
                $"Over16={slow16}, Over33={slow33}, " +
                $"Over50={slow50}, " +
                $"ConsecutiveOver33={maxConsecutive33}");

            _logger.LogInformation(
                $"[DATF-PERF] Recovery {label}: " +
                $"LastSlowOffset={lastSlowOffset:F2} ms, " +
                $"SlowFrameExcess={slowExcess:F2} ms");

            _logger.LogInformation(
                $"[DATF-PERF] GC {label}: " +
                $"Allocated={allocations / 1048576.0:F2} MiB, " +
                $"Pause={TimeSpan.FromTicks(gcTicks).TotalMilliseconds:F2} ms, " +
                $"Gen0={gen0}, Gen1={gen1}, Gen2={gen2}");
        }
    }
}
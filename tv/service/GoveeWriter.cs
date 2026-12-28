using System;
using System.Collections.Generic;
using System.Threading;

namespace Service
{
    // The Govee writer's pure pieces (v1.10.0), split out of GoveeBleOutput
    // so the test suite can exercise them (no Tizen dependencies — same
    // pattern as GoveeCrypto / GoveeWatchdog / GoveeZones).
    //
    // Why this file exists: until v1.9.0 the worker thread that planned
    // colours also wrote them, waiting for each GATT write task to complete
    // before issuing the next (GoveeTaskWait). Per-write completion on this
    // TV's stack is ~140 ms (v1.7.1's single-write path sustained ~7
    // writes/s), so a zone tick's 3–6 writes took ~0.4–0.9 s to drain
    // serially, and with latest-only coalescing the strip perpetually
    // displayed colours up to a tick old during motion — Dalton's "horrible
    // lag" on v1.9.0, whose send rate had tripled and whose acks stayed
    // ~12–24 ms fresh. The wait-per-write was the lag, not the link.
    //
    // v1.10.0 splits planning from writing: the worker publishes the newest
    // desired strip state here; a dedicated writer thread owns the GATT
    // writes, re-planning from the newest state as each write slot frees,
    // so the colours on the wire are never more than about one write
    // latency behind the picture. The pieces below are the thread-safe
    // hand-off (mailbox), the write-latency measurement (stats) and the
    // in-flight budget bookkeeping (tracker) that split needs.

    // One desired strip state, published by the worker (planner side) and
    // consumed by the writer. Immutable: a state is never mutated after
    // publication, so the hand-off needs no locking beyond the mailbox swap.
    //
    // Zones mode carries the per-segment target colours (segment order,
    // 3 bytes each — GoveeZoneMap.SegmentColours' output); the writer's
    // planner diffs them against what it has already handed to the stack.
    // Strip mode (the whole-strip fallback for non-14 layouts) carries one
    // colour plus a generation that changes on every publish: the fallback
    // has always resent its colour per capture frame, and the generation
    // is how the writer tells a fresh publish from the one it already
    // painted.
    sealed class GoveeDesiredState
    {
        public readonly byte[] SegmentTargets;   // zones mode; null in strip mode
        public readonly byte R, G, B;            // strip mode colour
        public readonly long Generation;         // strip mode publish counter

        private GoveeDesiredState(byte[] segmentTargets, byte r, byte g, byte b, long generation)
        {
            SegmentTargets = segmentTargets;
            R = r; G = g; B = b;
            Generation = generation;
        }

        public bool IsZones => SegmentTargets != null;

        public static GoveeDesiredState ForSegments(byte[] segmentTargets)
        {
            if (segmentTargets == null) throw new ArgumentNullException(nameof(segmentTargets));
            return new GoveeDesiredState(segmentTargets, 0, 0, 0, 0);
        }

        public static GoveeDesiredState ForStrip(byte r, byte g, byte b, long generation) =>
            new GoveeDesiredState(null, r, g, b, generation);
    }

    // The one-slot hand-off between the planner side and the writer: the
    // newest published state wins, a state the writer has not taken yet is
    // replaced (never queued), and Take() removes what it returns. This is
    // the same latest-only discipline the EdgeFrame mailbox has always had,
    // one level down — stale colours are dropped, never drained.
    sealed class GoveeStateMailbox
    {
        private GoveeDesiredState _slot;

        public void Publish(GoveeDesiredState state) => Interlocked.Exchange(ref _slot, state);

        public GoveeDesiredState Take() => Interlocked.Exchange(ref _slot, null);

        public void Clear() => Interlocked.Exchange(ref _slot, null);
    }

    // Write-latency accumulator for one status interval. Until v1.9.0 the
    // only latency evidence was negative: the 1000 ms slow-write threshold
    // never logged a completion, so the true per-write latency was never
    // measured (the ~140 ms figure is arithmetic from the old serial
    // path's throughput, not a measurement). Every completed write now
    // records its latency here; the GoveeStatus line drains the accumulator
    // every ~30 s and reports count / average / max for the interval, so
    // the retest can state the distribution instead of inferring it.
    sealed class GoveeWriteStats
    {
        private readonly object _gate = new object();
        private long _count;
        private long _sumMs;
        private long _maxMs;

        public void Record(long latencyMs)
        {
            if (latencyMs < 0) latencyMs = 0;
            lock (_gate)
            {
                _count++;
                _sumMs += latencyMs;
                if (latencyMs > _maxMs) _maxMs = latencyMs;
            }
        }

        // The interval's figures, resetting the accumulator. avgMs is the
        // mean latency over the interval (0 when nothing completed).
        public void Drain(out long count, out long avgMs, out long maxMs)
        {
            lock (_gate)
            {
                count = _count;
                avgMs = _count > 0 ? _sumMs / _count : 0;
                maxMs = _maxMs;
                _count = 0;
                _sumMs = 0;
                _maxMs = 0;
            }
        }
    }

    // The writer's in-flight budget: how many GATT write tasks may be
    // outstanding at once, and which of them has been outstanding too long.
    //
    // The budget exists so a wedged write can never accumulate company: at
    // most MaxInFlight tasks are ever handed to the stack per session, the
    // writer issues nothing more until one completes, and a write that has
    // been outstanding for longer than the caller's timeout is declared
    // wedged (TryWedge) — the same "a write completes in milliseconds or
    // never" rule the old blocking wait enforced, applied by inspection
    // instead of by sitting in the wait. A wedged write costs exactly one
    // teardown/reconnect cycle: the tracker is per-session and is thrown
    // away with it, and the abandoned task's late completion is ignored by
    // the caller's session check.
    sealed class GoveeWriteTracker
    {
        private sealed class Entry
        {
            public long Id;
            public string Kind;
            public long StartTicks;
        }

        private readonly object _gate = new object();
        private readonly List<Entry> _entries = new List<Entry>();
        private readonly int _maxInFlight;
        private long _nextId;

        public GoveeWriteTracker(int maxInFlight)
        {
            if (maxInFlight < 1) throw new ArgumentOutOfRangeException(nameof(maxInFlight));
            _maxInFlight = maxInFlight;
        }

        public int MaxInFlight => _maxInFlight;

        public int InFlight { get { lock (_gate) return _entries.Count; } }

        // Reserve a slot for a write about to be issued. Returns the
        // write's id, or -1 when the budget is exhausted (the caller waits
        // for a completion instead of issuing).
        public long Begin(string kind, long nowTicks)
        {
            lock (_gate)
            {
                if (_entries.Count >= _maxInFlight) return -1;
                long id = ++_nextId;
                _entries.Add(new Entry { Id = id, Kind = kind, StartTicks = nowTicks });
                return id;
            }
        }

        // A write finished (completed, faulted or cancelled — the caller
        // classifies). False when the id is unknown (already reaped).
        public bool Complete(long id)
        {
            lock (_gate)
            {
                for (int i = 0; i < _entries.Count; i++)
                {
                    if (_entries[i].Id != id) continue;
                    _entries.RemoveAt(i);
                    return true;
                }
                return false;
            }
        }

        // The oldest write that has been outstanding for more than
        // timeoutMs, if any: that write is wedged and the session should
        // be torn down. Strictly greater, matching GoveeTaskWait's "has
        // not completed within N ms" semantics.
        public bool TryWedge(long nowTicks, int timeoutMs, out long id, out string kind)
        {
            lock (_gate)
            {
                Entry oldest = null;
                foreach (var e in _entries)
                    if (oldest == null || e.StartTicks < oldest.StartTicks) oldest = e;
                if (oldest != null && nowTicks - oldest.StartTicks > timeoutMs)
                {
                    id = oldest.Id;
                    kind = oldest.Kind;
                    return true;
                }
                id = -1;
                kind = null;
                return false;
            }
        }

        // Forget everything (session end). Late completions for forgotten
        // ids simply find nothing.
        public void Clear()
        {
            lock (_gate) _entries.Clear();
        }
    }
}

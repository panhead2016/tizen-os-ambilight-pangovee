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
    // before issuing the next (GoveeTaskWait). A zone tick's 3–6 writes
    // therefore drained serially — waits, pacing measured from completion,
    // mailbox turnaround — and with latest-only coalescing the strip
    // perpetually displayed colours up to a tick old during motion:
    // Dalton's "horrible lag" on v1.9.0, whose send rate had tripled and
    // whose acks stayed ~12–24 ms fresh. The wait-per-write was the lag,
    // not the link. (The per-write completion time itself was never the
    // cost: when v1.10.0 finally measured it, writes complete in ~3 ms on
    // average — see GoveeWriteStats.)
    //
    // v1.10.0 splits planning from writing: the worker publishes the newest
    // desired strip state here; a dedicated writer thread owns the GATT
    // writes, re-planning from the newest state as each write slot frees,
    // so the colours on the wire are never more than about one write
    // latency behind the picture. The pieces below are the thread-safe
    // hand-off (mailbox), the write-latency measurement (stats), the
    // in-flight budget bookkeeping (tracker) that split needs, and — since
    // v1.11.0 — the abandon bookkeeping: a write that never completes is
    // abandoned in place (its slot freed, its commit rolled back) instead
    // of costing the session, and only a CLUSTER of abandons with no
    // completions between them is treated as a dead stack (the guard).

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
    // measured directly. Every completed write now records its latency
    // here; the GoveeStatus line drains the accumulator every ~30 s and
    // reports count / average / max for the interval, so the retest can
    // state the distribution instead of inferring it. Since v1.11.0 the
    // accumulator also counts the interval's ABANDONED writes (writes the
    // stack never completed and the writer gave up on) — the retest's key
    // number now that an abandon costs a frame-group, not the session.
    sealed class GoveeWriteStats
    {
        private readonly object _gate = new object();
        private long _count;
        private long _sumMs;
        private long _maxMs;
        private long _abandons;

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

        // A write was abandoned (never completed within the bound). It has
        // no latency to record — it never completed — only the count.
        public void RecordAbandon()
        {
            lock (_gate) _abandons++;
        }

        // The interval's figures, resetting the accumulator. avgMs is the
        // mean latency over the interval (0 when nothing completed).
        public void Drain(out long count, out long avgMs, out long maxMs, out long abandons)
        {
            lock (_gate)
            {
                count = _count;
                avgMs = _count > 0 ? _sumMs / _count : 0;
                maxMs = _maxMs;
                abandons = _abandons;
                _count = 0;
                _sumMs = 0;
                _maxMs = 0;
                _abandons = 0;
            }
        }
    }

    // What the reap needs to dispose of one abandoned write: everything
    // the writer recorded at issue time so the write's optimistic effects
    // can be undone. Mask/Generation identify the planner commit the write
    // carried (a colour group's segment mask; a whole-strip paint's
    // generation); RetryPlain is set only for session one-shots (power,
    // brightness), whose plain frame the writer re-queues — losing one
    // would leave the lamp off or dim for the whole session, where a lost
    // colour frame is corrected by the next plan.
    struct GoveeAbandonedWrite
    {
        public long Id;
        public string Kind;
        public long OutstandingMs;
        public ulong Mask;
        public long Generation;
        public byte[] RetryPlain;
    }

    // The writer's in-flight budget: how many GATT write tasks may be
    // outstanding at once, and which of them has been outstanding too long.
    //
    // The budget exists so writes can never accumulate: at most
    // MaxInFlight tasks are ever handed to the stack per session, and the
    // writer issues nothing more until one completes or is abandoned.
    //
    // Until v1.10.1 a write outstanding past the bound was declared
    // "wedged" and the session was torn down for it — the same "a write
    // completes in milliseconds or never" rule the old blocking wait
    // enforced, applied by inspection instead of by sitting in the wait.
    // A full night's logs (every build, 2026-12-28) falsified the
    // teardown: the wedge is per-WRITE roulette on this stack (roughly
    // one never-completing write per 300–900, independent of rate,
    // overlap, pacing and patience — see GOVEE_NOTES v1.11.0), the lamp
    // keeps acking around a wedged write, and every reconnect was
    // self-inflicted. Since v1.11.0 the reap ABANDONS the write instead
    // (TryAbandon): the entry is removed, the slot freed, and the caller
    // rolls the write's commit back — the session continues, and the
    // link's life is judged only by lamp traffic (the watchdog) and by
    // the abandon cluster guard. The abandoned task itself is never
    // awaited again; its late completion, if the stack ever produces
    // one, finds no entry here and is swallowed by the caller.
    sealed class GoveeWriteTracker
    {
        private sealed class Entry
        {
            public long Id;
            public string Kind;
            public long StartTicks;
            public ulong Mask;
            public long Generation;
            public byte[] RetryPlain;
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
        public long Begin(string kind, long nowTicks) => Begin(kind, nowTicks, 0, -1, null);

        // As above, carrying the rollback descriptor the reap hands back
        // if this write is the one that never completes (see
        // GoveeAbandonedWrite).
        public long Begin(string kind, long nowTicks, ulong mask, long generation, byte[] retryPlain)
        {
            lock (_gate)
            {
                if (_entries.Count >= _maxInFlight) return -1;
                long id = ++_nextId;
                _entries.Add(new Entry
                {
                    Id = id,
                    Kind = kind,
                    StartTicks = nowTicks,
                    Mask = mask,
                    Generation = generation,
                    RetryPlain = retryPlain,
                });
                return id;
            }
        }

        // A write finished (completed, faulted or cancelled — the caller
        // classifies). False when the id is unknown: the write was
        // already abandoned by the reap, and its late finish is not news.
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

        // The reap: if the OLDEST outstanding write has been outstanding
        // for more than timeoutMs, remove it (freeing its slot) and hand
        // back its descriptor so the caller can roll its commit back and
        // count it. Strictly greater, matching GoveeTaskWait's "has not
        // completed within N ms" semantics. One write per call — the
        // caller loops if it wants them all.
        public bool TryAbandon(long nowTicks, int timeoutMs, out GoveeAbandonedWrite abandoned)
        {
            lock (_gate)
            {
                Entry oldest = null;
                foreach (var e in _entries)
                    if (oldest == null || e.StartTicks < oldest.StartTicks) oldest = e;
                if (oldest != null && nowTicks - oldest.StartTicks > timeoutMs)
                {
                    _entries.Remove(oldest);
                    abandoned = new GoveeAbandonedWrite
                    {
                        Id = oldest.Id,
                        Kind = oldest.Kind,
                        OutstandingMs = nowTicks - oldest.StartTicks,
                        Mask = oldest.Mask,
                        Generation = oldest.Generation,
                        RetryPlain = oldest.RetryPlain,
                    };
                    return true;
                }
                abandoned = default;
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

    // The cluster guard: when are abandoned writes a dead stack rather
    // than the background per-write roulette?
    //
    // The roulette is independent per write (measured worst case ~1 in
    // 300), so abandons in a healthy session are isolated — hundreds of
    // completions land between them. A stack queue-jam has the opposite
    // signature: EVERY write stops completing, so abandons arrive back
    // to back with no completion in between, each costing the full
    // abandon bound (1500 ms). ClusterLimit consecutive abandons is
    // therefore the discriminator: under the roulette the chance of 4
    // in a row is ~(1/300)^3 ≈ 4e-8 per abandon — it does not happen —
    // while in a jam it fires ~6 s after the first wedge, ahead of the
    // traffic watchdog's 10 s (which the jam would trip anyway; a stray
    // notification can hold the watchdog off, but nothing holds this
    // off except a completion, and a completion is exactly what a jam
    // never produces). A rate window (e.g. ">5 abandons in 30 s") was
    // considered and rejected as the trigger: at a sweep's ~40
    // writes/s the roulette alone expects ~4 abandons per 30 s at the
    // pessimistic end of the measured rate, so a window count would
    // false-fire on exactly the content the abandon design exists to
    // save. The trailing-window count is still kept — for the drop's
    // log line, not for the decision.
    sealed class GoveeAbandonGuard
    {
        public const int ClusterLimit = 4;
        public const int WindowMs = 30000;

        private readonly object _gate = new object();
        private readonly Queue<long> _window = new Queue<long>();   // abandon ticks inside the window
        private int _consecutive;

        // One more write was abandoned. Returns true when the abandons
        // have clustered into a jam and the session should be dropped.
        // consecutive / windowCount describe the cluster for the log.
        public bool RecordAbandon(long nowTicks, out int consecutive, out int windowCount)
        {
            lock (_gate)
            {
                _consecutive++;
                _window.Enqueue(nowTicks);
                while (_window.Count > 0 && nowTicks - _window.Peek() > WindowMs) _window.Dequeue();
                consecutive = _consecutive;
                windowCount = _window.Count;
                return _consecutive >= ClusterLimit;
            }
        }

        // A write completed: the run of consecutive abandons is over.
        // (The window keeps its history — it is a rate record, not a
        // run.)
        public void RecordCompletion()
        {
            lock (_gate) _consecutive = 0;
        }

        public int Consecutive { get { lock (_gate) return _consecutive; } }
    }
}

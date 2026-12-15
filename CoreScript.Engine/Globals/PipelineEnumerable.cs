using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace CoreScript.Engine.Globals
{
    /// <summary>
    /// An IEnumerable&lt;T&gt; wrapper that shadows standard LINQ filtering
    /// methods with pipeline-aware versions.  C# resolves instance methods
    /// before <c>System.Linq</c> extension methods, so chaining
    /// <c>.Where()</c> on a <c>PipelineEnumerable&lt;T&gt;</c>
    /// automatically reports the element count to
    /// <c>ExecutionGlobals.PipelineDiagnostics</c>.
    /// </summary>
    /// <example>
    /// <code>
    /// GetElements&lt;Wall&gt;()
    ///     .Where(w => w.WallType.Kind != WallKind.Curtain)
    ///     .GroupByParam("Base Constraint", "Area", "m2")
    ///     .Table();
    /// // Pipeline: [593 → 29 → 9 → table]
    /// </code>
    /// </example>
    public class PipelineEnumerable<T> : IEnumerable<T>
    {
        protected readonly List<T> _items;

        /// <summary>
        /// True when this instance has already pushed its count to PipelineDiagnostics.
        /// Prevents TrackEnumerable from double-tracking wrapped PipelineEnumerable results.
        /// </summary>
        internal bool AlreadyTracked { get; set; }

        /// <summary>
        /// True when this sequence is a stage of a GetElements pipeline — set by the
        /// rewriter's <c>TrackSource</c> and preserved through every stage.  Only then do
        /// LINQ filters/narrowing operators report a count; a plain <c>List&lt;T&gt;</c>
        /// processed in a loop stays silent.
        /// </summary>
        internal bool FromPipeline { get; set; }

        /// <summary>
        /// Wrap an existing sequence.  Elements are realised immediately
        /// so the count is known for pipeline reporting.
        /// </summary>
        public PipelineEnumerable(IEnumerable<T> source)
        {
            _items = source as List<T> ?? source.ToList();
        }

        /// <summary>
        /// Wrap and optionally push the initial count into the pipeline.
        /// </summary>
        internal PipelineEnumerable(IEnumerable<T> source, bool track)
        {
            _items = source as List<T> ?? source.ToList();
            if (track)
            {
                ExecutionGlobals.Current.Value?.PipelineDiagnostics.Add(_items.Count);
                AlreadyTracked = true;
            }
        }

        /// <summary>
        /// Builds the next stage.  A filtering stage (Where, Take, Skip, …) reports its
        /// resulting count when this chain came from a GetElements source; a transformation
        /// (Select, OrderBy, …) is silent and only carries the chain forward.
        /// </summary>
        private PipelineEnumerable<T> Stage(IEnumerable<T> source, bool filter)
        {
            var result = new PipelineEnumerable<T>(source) { FromPipeline = FromPipeline, AlreadyTracked = true };
            if (filter && FromPipeline)
                ExecutionGlobals.TrackPipeline(result.Count);
            return result;
        }

        /// <summary>
        /// Filters the sequence and reports the remaining element count
        /// to <c>PipelineDiagnostics</c>.
        /// </summary>
        public PipelineEnumerable<T> Where(Func<T, bool> predicate) => Stage(_items.Where(predicate), filter: true);

        /// <summary>
        /// Indexed overload — same filtering + pipeline reporting.
        /// </summary>
        public PipelineEnumerable<T> Where(Func<T, int, bool> predicate) => Stage(_items.Where(predicate), filter: true);

        // ── Silent transformations (keep the chain pipeline-aware) ────────

        public PipelineEnumerable<U> Select<U>(Func<T, U> selector)
            => new PipelineEnumerable<U>(_items.Select(selector)) { FromPipeline = FromPipeline, AlreadyTracked = true };

        public PipelineEnumerable<U> Select<U>(Func<T, int, U> selector)
            => new PipelineEnumerable<U>(_items.Select(selector)) { FromPipeline = FromPipeline, AlreadyTracked = true };

        public PipelineEnumerable<U> SelectMany<U>(Func<T, IEnumerable<U>> selector)
            => new PipelineEnumerable<U>(_items.SelectMany(selector)) { FromPipeline = FromPipeline, AlreadyTracked = true };

        public PipelineEnumerable<U> SelectMany<U>(Func<T, int, IEnumerable<U>> selector)
            => new PipelineEnumerable<U>(_items.SelectMany(selector)) { FromPipeline = FromPipeline, AlreadyTracked = true };

        public PipelineEnumerable<T> Reverse() => Stage(Enumerable.Reverse(_items), filter: false);

        public PipelineEnumerable<U> Cast<U>()
            => new PipelineEnumerable<U>(_items.Cast<U>()) { FromPipeline = FromPipeline, AlreadyTracked = true };

        public PipelineOrderedEnumerable<T> OrderBy<TKey>(Func<T, TKey> keySelector)
            => new PipelineOrderedEnumerable<T>(_items.OrderBy(keySelector), FromPipeline);

        public PipelineOrderedEnumerable<T> OrderBy<TKey>(Func<T, TKey> keySelector, IComparer<TKey> comparer)
            => new PipelineOrderedEnumerable<T>(_items.OrderBy(keySelector, comparer), FromPipeline);

        public PipelineOrderedEnumerable<T> OrderByDescending<TKey>(Func<T, TKey> keySelector)
            => new PipelineOrderedEnumerable<T>(_items.OrderByDescending(keySelector), FromPipeline);

        public PipelineOrderedEnumerable<T> OrderByDescending<TKey>(Func<T, TKey> keySelector, IComparer<TKey> comparer)
            => new PipelineOrderedEnumerable<T>(_items.OrderByDescending(keySelector, comparer), FromPipeline);

        // ── Narrowing operators (a subset of the input; report the result) ─

        public PipelineEnumerable<T> Take(int count) => Stage(_items.Take(count), filter: true);

        public PipelineEnumerable<T> Skip(int count) => Stage(_items.Skip(count), filter: true);

        public PipelineEnumerable<T> TakeWhile(Func<T, bool> predicate) => Stage(_items.TakeWhile(predicate), filter: true);

        public PipelineEnumerable<T> TakeWhile(Func<T, int, bool> predicate) => Stage(_items.TakeWhile(predicate), filter: true);

        public PipelineEnumerable<T> SkipWhile(Func<T, bool> predicate) => Stage(_items.SkipWhile(predicate), filter: true);

        public PipelineEnumerable<T> SkipWhile(Func<T, int, bool> predicate) => Stage(_items.SkipWhile(predicate), filter: true);

        public PipelineEnumerable<T> Distinct() => Stage(_items.Distinct(), filter: true);

        public PipelineEnumerable<T> Distinct(IEqualityComparer<T> comparer) => Stage(_items.Distinct(comparer), filter: true);

        public PipelineEnumerable<U> OfType<U>()
        {
            var result = new PipelineEnumerable<U>(_items.OfType<U>()) { FromPipeline = FromPipeline, AlreadyTracked = true };
            if (FromPipeline)
                ExecutionGlobals.TrackPipeline(result.Count);
            return result;
        }

        // ── IEnumerable<T> ────────────────────────────────────────────

        public IEnumerator<T> GetEnumerator() => _items.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        /// <summary>Expose the realised count without re-enumeration.</summary>
        public int Count => _items.Count;
    }

    /// <summary>
    /// An ordered pipeline stage (OrderBy/ThenBy).  Keeps the <c>IOrderedEnumerable&lt;T&gt;</c>
    /// contract so <c>ThenBy</c> still compiles, and carries the pipeline flag so a following
    /// <c>Take</c>/<c>Skip</c>/<c>Where</c> reports its count.
    /// </summary>
    public sealed class PipelineOrderedEnumerable<T> : PipelineEnumerable<T>, IOrderedEnumerable<T>
    {
        private readonly IOrderedEnumerable<T> _source;

        internal PipelineOrderedEnumerable(IOrderedEnumerable<T> source, bool fromPipeline) : base(source)
        {
            _source = source;
            FromPipeline = fromPipeline;
            AlreadyTracked = true;
        }

        public IOrderedEnumerable<T> CreateOrderedEnumerable<TKey>(
            Func<T, TKey> keySelector, IComparer<TKey> comparer, bool descending)
            => new PipelineOrderedEnumerable<T>(
                _source.CreateOrderedEnumerable(keySelector, comparer, descending), FromPipeline);

        public PipelineOrderedEnumerable<T> ThenBy<TKey>(Func<T, TKey> keySelector)
            => new PipelineOrderedEnumerable<T>(_source.CreateOrderedEnumerable(keySelector, null, false), FromPipeline);

        public PipelineOrderedEnumerable<T> ThenBy<TKey>(Func<T, TKey> keySelector, IComparer<TKey> comparer)
            => new PipelineOrderedEnumerable<T>(_source.CreateOrderedEnumerable(keySelector, comparer, false), FromPipeline);

        public PipelineOrderedEnumerable<T> ThenByDescending<TKey>(Func<T, TKey> keySelector)
            => new PipelineOrderedEnumerable<T>(_source.CreateOrderedEnumerable(keySelector, null, true), FromPipeline);

        public PipelineOrderedEnumerable<T> ThenByDescending<TKey>(Func<T, TKey> keySelector, IComparer<TKey> comparer)
            => new PipelineOrderedEnumerable<T>(_source.CreateOrderedEnumerable(keySelector, comparer, true), FromPipeline);
    }
}

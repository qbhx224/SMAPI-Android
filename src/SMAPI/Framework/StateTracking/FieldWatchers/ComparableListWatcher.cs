using System.Collections.Generic;
using StardewValley.Extensions;

namespace StardewModdingAPI.Framework.StateTracking.FieldWatchers;

/// <summary>A watcher which detects changes to a collection of values using a specified <see cref="IEqualityComparer{T}"/> instance.</summary>
/// <typeparam name="TValue">The value type within the collection.</typeparam>
internal class ComparableListWatcher<TValue> : BaseDisposableWatcher, ICollectionWatcher<TValue>
{
    /*********
    ** Fields
    *********/
    /// <summary>The collection to watch.</summary>
    private readonly ICollection<TValue> CurrentValues;

    /// <summary>The collection as an indexed list, when supported.</summary>
    private readonly IList<TValue>? CurrentList;

    /// <summary>The comparer used by the list snapshot and the set diff.</summary>
    private readonly IEqualityComparer<TValue> Comparer;

    /// <summary>The previous sequence for the unchanged-list fast path.</summary>
    private readonly List<TValue>? LastSnapshot;

    /// <summary>The values during the previous update.</summary>
    private HashSet<TValue> LastValues;

    /// <summary>A pooled set used to update <see cref="LastValues"/> each update.</summary>
    private HashSet<TValue> NewValues;

    /// <summary>The pairs added since the last reset.</summary>
    private readonly List<TValue> AddedImpl = [];

    /// <summary>The pairs removed since the last reset.</summary>
    private readonly List<TValue> RemovedImpl = [];


    /*********
    ** Accessors
    *********/
    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public bool IsChanged { get; private set; }

    /// <inheritdoc />
    public IReadOnlyCollection<TValue> Added => this.AddedImpl;

    /// <inheritdoc />
    public IReadOnlyCollection<TValue> Removed => this.RemovedImpl;


    /*********
    ** Public methods
    *********/
    /// <summary>Construct an instance.</summary>
    /// <param name="name">A name which identifies what the watcher is watching, used for troubleshooting.</param>
    /// <param name="values">The collection to watch.</param>
    /// <param name="comparer">The equality comparer which indicates whether two values are the same.</param>
    public ComparableListWatcher(string name, ICollection<TValue> values, IEqualityComparer<TValue> comparer)
    {
        this.Name = name;
        this.CurrentValues = values;
        this.CurrentList = values as IList<TValue>;
        this.Comparer = comparer;
        this.LastSnapshot = this.CurrentList is null ? null : new List<TValue>(values.Count);
        this.LastValues = new HashSet<TValue>(comparer);
        this.NewValues = new HashSet<TValue>(comparer);
    }

    /// <inheritdoc />
    public void Update()
    {
        this.AssertNotDisposed();
        this.IsChanged = false;

        // optimize for zero items
        int count = this.CurrentValues.Count;
        if (count == 0)
        {
            this.LastSnapshot?.Clear();
            this.NewValues.Clear();
            if (this.LastValues.Count > 0)
            {
                this.RemovedImpl.AddRange(this.LastValues);
                this.LastValues.Clear();
                this.IsChanged = true;
            }
            return;
        }

        if (this.CurrentList is { } list && this.LastSnapshot is { } snapshot && count == snapshot.Count)
        {
            int i = 0;
            for (; i < count; i++)
            {
                if (!this.Comparer.Equals(list[i], snapshot[i]))
                    break;
            }
            if (i == count)
                return;
        }

        // get new values
        this.NewValues.Clear();
        this.NewValues.AddRange(this.CurrentValues);

        // detect changes
        bool changed = false;
        foreach (TValue value in this.LastValues)
        {
            if (!this.NewValues.Contains(value))
            {
                this.RemovedImpl.Add(value);
                changed = true;
            }
        }
        foreach (TValue value in this.NewValues)
        {
            if (!this.LastValues.Contains(value))
            {
                this.AddedImpl.Add(value);
                changed = true;
            }
        }

        // save result
        if (changed)
        {
            this.IsChanged = true;
            (this.LastValues, this.NewValues) = (this.NewValues, this.LastValues); // reuse the now-unused previous 'LastValues' set on the next update
        }

        if (this.LastSnapshot is not null)
        {
            this.LastSnapshot.Clear();
            this.LastSnapshot.AddRange(this.CurrentValues);
        }
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        base.Dispose();
        this.LastSnapshot?.Clear();
    }

    /// <inheritdoc />
    public void Reset()
    {
        this.AssertNotDisposed();

        this.AddedImpl.Clear();
        this.RemovedImpl.Clear();
        this.IsChanged = false;
    }
}

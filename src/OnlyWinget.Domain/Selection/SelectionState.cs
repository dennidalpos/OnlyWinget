namespace OnlyWinget.Domain.Selection;

public sealed class SelectionState<TKey>
    where TKey : notnull
{
    private readonly HashSet<TKey> available = [];
    private readonly HashSet<TKey> selected = [];

    public IReadOnlyCollection<TKey> Available => available;

    public IReadOnlyCollection<TKey> Selected => selected;

    public SelectionHeaderState HeaderState
    {
        get
        {
            if (available.Count == 0 || selected.Count == 0)
            {
                return SelectionHeaderState.Unchecked;
            }

            return selected.Count == available.Count
                ? SelectionHeaderState.Checked
                : SelectionHeaderState.Mixed;
        }
    }

    public bool IsSelected(TKey key) => selected.Contains(key);

    public void ReplaceAvailable(IEnumerable<TKey> keys, bool selectAvailable = false)
    {
        available.Clear();
        available.UnionWith(keys);
        selected.IntersectWith(available);
        if (selectAvailable)
        {
            selected.UnionWith(available);
        }
    }

    /// <summary>Replaces the available keys, keeps the current choices and selects only the keys that were not available before.</summary>
    public void UpdateAvailable(IEnumerable<TKey> keys)
    {
        var updated = keys.ToArray();
        var added = updated.Where(key => !available.Contains(key)).ToArray();
        ReplaceAvailable(updated);
        selected.UnionWith(added);
    }

    public void ClearSelection()
    {
        selected.Clear();
    }

    public void SetSelected(TKey key, bool isSelected)
    {
        if (!IsAvailable(key)) return;

        if (isSelected)
        {
            selected.Add(key);
            return;
        }

        selected.Remove(key);
    }

    public void Toggle(TKey key)
    {
        if (!IsAvailable(key)) return;

        if (!selected.Remove(key))
        {
            selected.Add(key);
        }
    }

    public void ToggleAll()
    {
        if (available.Count == 0)
        {
            return;
        }

        if (selected.Count == available.Count)
        {
            selected.Clear();
            return;
        }

        selected.Clear();
        selected.UnionWith(available);
    }

    private bool IsAvailable(TKey key) => available.Contains(key);
}

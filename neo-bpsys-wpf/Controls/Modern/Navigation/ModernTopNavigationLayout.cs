#nullable enable

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

// WPF adaptation of NavigationView::ShrinkTopNavigationSize, SelectOverflowItem,
// FindMovableItemsRecoverToPrimaryList and TopNavigationViewDataProvider (MIT).
internal sealed class ModernTopNavigationLayout
{
    private readonly HashSet<ModernNavigationEntry> _primary = [];
    private ModernNavigationEntry[] _items = [];

    public (IReadOnlyList<int> Primary, IReadOnlyList<int> Overflow) Partition(
        IReadOnlyList<ModernNavigationEntry> items, IReadOnlyList<double> widths,
        double available, double overflowWidth, ModernNavigationEntry? selected)
    {
        available = Math.Max(0, available);
        if (!_items.SequenceEqual(items))
        {
            // OnTopNavDataSourceChanged resets the partition before measuring the edited source.
            _primary.Clear();
            _primary.UnionWith(items);
            _items = items.ToArray();
        }
        if (items.Count == 0) return ([], []);
        var hadOverflow = _primary.Count < items.Count;
        if (widths.Sum() + (hadOverflow ? 5 : 0) <= available)
        {
            _primary.UnionWith(items);
            return Result();
        }
        var capacity = Math.Max(0, available - overflowWidth);
        var primaryWidth = Enumerable.Range(0, items.Count).Where(i => _primary.Contains(items[i])).Sum(i => widths[i]);
        if (selected is not null && items.Contains(selected) && !_primary.Contains(selected))
        {
            // SelectOverflowItem: calculate both sets against the original split, then exchange.
            var index = Array.IndexOf(_items, selected);
            var required = primaryWidth + widths[index] - capacity;
            var remove = MovableFromEnd(required, null);
            var recoverWidth = remove.Sum(i => widths[i]) - required;
            var add = Recover(recoverWidth, [index]);
            foreach (var i in add) _primary.Add(items[i]);
            _primary.Add(selected);
            foreach (var i in remove) _primary.Remove(items[i]);
            // NeedRearrangeOfTopElementsAfterOverflowSelectionChanged: a selected item in
            // the middle must remain adjacent to its original neighbours. Remeasure/shrink
            // from the complete source if an earlier promotion left a disjoint sequence.
            var primaryIndices = Enumerable.Range(0, items.Count).Where(i => _primary.Contains(items[i])).ToArray();
            var position = Array.IndexOf(primaryIndices, index);
            if (position < primaryIndices.Length - 1
                && ((position > 0 && primaryIndices[position - 1] != index - 1)
                    || primaryIndices.Skip(position + 1).Where((value, offset) => value != index + offset + 1).Any()))
                _primary.UnionWith(items);
        }
        primaryWidth = Enumerable.Range(0, items.Count).Where(i => _primary.Contains(items[i])).Sum(i => widths[i]);
        if (primaryWidth > capacity)
        {
            // ShrinkTopNavigationSize first removes items beyond the measured viewport,
            // without charging the selected item against this first pass.
            var consumed = 0d;
            var beyond = new List<int>();
            for (var i = 0; i < items.Count; i++)
            {
                if (!_primary.Contains(items[i]) || ReferenceEquals(items[i], selected)) continue;
                consumed += widths[i];
                if (consumed > capacity) beyond.Add(i);
            }
            if (beyond.Count == _primary.Count) beyond.RemoveAt(0);
            foreach (var i in beyond) _primary.Remove(items[i]);
            primaryWidth = Enumerable.Range(0, items.Count).Where(i => _primary.Contains(items[i])).Sum(i => widths[i]);
            var remove = MovableFromEnd(primaryWidth - capacity, selected);
            if (remove.Count == _primary.Count) remove.RemoveAt(remove.Count - 1);
            foreach (var i in remove) _primary.Remove(items[i]);
        }
        else if (hadOverflow)
        {
            foreach (var i in Recover(capacity - primaryWidth, [])) _primary.Add(items[i]);
        }
        if (_primary.Count == 0) _primary.Add(selected is not null && items.Contains(selected) ? selected : items[0]);
        return Result();

        List<int> MovableFromEnd(double required, ModernNavigationEntry? excluded)
        {
            var result = new List<int>();
            for (var i = items.Count - 1; i >= 0 && required > 0; i--)
            {
                if (!_primary.Contains(items[i]) || ReferenceEquals(items[i], excluded)) continue;
                result.Add(i);
                required -= widths[i];
            }
            return result;
        }
        List<int> Recover(double remaining, IReadOnlyList<int> included)
        {
            var result = included.ToList();
            remaining -= included.Sum(i => widths[i]);
            var i = 0;
            for (; i < items.Count && remaining > 0; i++)
            {
                if (_primary.Contains(items[i]) || included.Contains(i)) continue;
                if (widths[i] > remaining) break;
                result.Add(i);
                remaining -= widths[i];
            }
            // Upstream reserves the final overflow item until the full recovery grace fits.
            if (i == items.Count && result.Count > 0) result.RemoveAt(result.Count - 1);
            return result;
        }
        (IReadOnlyList<int>, IReadOnlyList<int>) Result() => (
            Enumerable.Range(0, items.Count).Where(i => _primary.Contains(items[i])).ToArray(),
            Enumerable.Range(0, items.Count).Where(i => !_primary.Contains(items[i])).ToArray());
    }
}

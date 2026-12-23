namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed class TrimCandidateHeap
{
    private readonly List<(int Position, double Density)> _items = [default];

    private int Count => _items.Count - 1;

    public void Insert(int position, double density)
    {
        _items.Add((position, density));
        var slot = Count;
        var moving = _items[slot];
        while (slot >= 2 && _items[slot / 2].Density > moving.Density)
        {
            _items[slot] = _items[slot / 2];
            slot /= 2;
        }

        _items[slot] = moving;
    }

    public bool TryRemove(out int position)
    {
        position = 0;
        if (Count == 0)
        {
            return false;
        }

        position = _items[1].Position;
        _items[1] = _items[Count];
        _items.RemoveAt(Count);
        if (Count < 2)
        {
            return true;
        }

        var moving = _items[1];
        var slot = 1;
        do
        {
            var child = slot * 2;
            if (child < Count && _items[child].Density > _items[child + 1].Density)
            {
                child++;
            }

            if (_items[child].Density > moving.Density)
            {
                break;
            }

            _items[slot] = _items[child];
            slot = child;
        }
        while (slot <= Count / 2);

        _items[slot] = moving;
        return true;
    }
}

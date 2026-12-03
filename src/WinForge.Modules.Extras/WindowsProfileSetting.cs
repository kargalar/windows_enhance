using System.Text.Json;

namespace WinForge.Modules.Extras;

internal sealed class WindowsProfileSetting<T>(Func<T> read, Action<T, uint> write, string stateKey, string valueName) where T : struct, IEquatable<T>
{
    private const uint SpifUpdateIniFile = 0x01;
    private sealed record Change(T Original, T Applied, T? PendingFrom = null);

    private Change? _change;
    private bool _keep;

    public T? Baseline => _change?.Original;
    public T Read() => read();

    public void LoadBackup()
    {
        _change = Reg.ReadValue(stateKey, valueName) is string json ? JsonSerializer.Deserialize<Change>(json) : null;
        _keep = _change is not null;
    }

    public T ChangePersistence(bool keep, T current)
    {
        if (_keep == keep) return current;
        current = Restore(current);
        _keep = keep;
        return current;
    }

    public void Apply(T current, T desired)
    {
        if (current.Equals(desired)) return;
        var original = Owns(current) ? _change!.Original : current;
        Set(current, desired, original);
    }

    public void Restore()
    {
        if (_change is not null) Restore(read());
    }

    public T Restore(T current)
    {
        if (Owns(current) && !_change!.Original.Equals(current))
        {
            var original = _change.Original;
            Set(current, original, original);
            return original;
        }
        if (_change is not null) SaveBackup(null);
        return current;
    }

    private bool Owns(T current) => _change is { } change &&
        (current.Equals(change.Applied) || (change.PendingFrom is { } from && current.Equals(from)));

    private void Set(T current, T desired, T original)
    {
        var previous = _change;
        // Write recovery data before changing the Windows profile.
        if (_keep) SaveBackup(new(original, desired, current));
        try { write(desired, _keep ? SpifUpdateIniFile : 0); }
        catch
        {
            if (_keep) SaveBackup(previous);
            throw;
        }
        SaveBackup(original.Equals(desired) ? null : new(original, desired));
    }

    private void SaveBackup(Change? change)
    {
        if (_keep)
        {
            if (change is null) Reg.DeleteValue(stateKey, valueName);
            else Reg.WriteString(stateKey, valueName, JsonSerializer.Serialize(change));
        }
        _change = change;
    }
}

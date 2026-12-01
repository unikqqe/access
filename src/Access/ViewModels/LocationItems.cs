using System.Collections.ObjectModel;
using Access.Core.Windscribe;

namespace Access.ViewModels;

public sealed class LocationItem : Observable
{
    bool _expanded;
    public Location Model { get; }
    public ObservableCollection<DataCenterItem> DataCenters { get; }
    public string Name => Model.Name;
    public string CountryCode => Model.CountryCode;
    public string Flag => FlagEmoji(Model.CountryCode);
    public bool IsExpanded { get => _expanded; set => Set(ref _expanded, value); }
    /// <summary>Position in Windscribe's server list (the "Default" sort).</summary>
    public int Index { get; }

    public LocationItem(Location model, int index)
    {
        Model = model;
        Index = index;
        DataCenters = new(model.DataCenters.Select((d, i) => new DataCenterItem(this, d, i)));
    }

    public int? BestPing => DataCenters.Where(d => d.PingMs.HasValue).Select(d => d.PingMs).Min();
    public string BestPingText => BestPing is int p ? $"{p} ms" : "";
    internal void PingUpdated() { OnPropertyChanged(nameof(BestPing)); OnPropertyChanged(nameof(BestPingText)); }

    static string FlagEmoji(string cc)
    {
        if (cc.Length != 2 || !char.IsLetter(cc[0]) || !char.IsLetter(cc[1])) return "🌐";
        cc = cc.ToUpperInvariant();
        return char.ConvertFromUtf32(0x1F1E6 + cc[0] - 'A') + char.ConvertFromUtf32(0x1F1E6 + cc[1] - 'A');
    }
}

public sealed class DataCenterItem : Observable
{
    int? _ping;
    bool _measuring, _selected;
    public LocationItem Parent { get; }
    public DataCenter Model { get; }
    public string Name => Model.DisplayName;
    public int HostCount => Model.Hosts.Count;
    /// <summary>Position within its country in Windscribe's server list (the "Default" sort).</summary>
    public int Index { get; }

    public DataCenterItem(LocationItem parent, DataCenter model, int index) { Parent = parent; Model = model; Index = index; }

    public int? PingMs
    {
        get => _ping;
        set { if (Set(ref _ping, value)) { OnPropertyChanged(nameof(PingText)); OnPropertyChanged(nameof(PingLevel)); Parent.PingUpdated(); } }
    }

    /// <summary>This is the server Connect will use (highlighted in the list).</summary>
    public bool IsSelected { get => _selected; set => Set(ref _selected, value); }

    public bool Measuring { get => _measuring; set { if (Set(ref _measuring, value)) OnPropertyChanged(nameof(PingText)); } }

    public string PingText => Measuring ? "…" : PingMs is int p ? $"{p} ms" : "—";

    /// <summary>0 = unknown, 1 = good, 2 = ok, 3 = slow.</summary>
    public int PingLevel => PingMs switch { null => 0, < 150 => 1, < 350 => 2, _ => 3 };
}

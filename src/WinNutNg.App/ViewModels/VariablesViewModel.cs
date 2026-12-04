using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinNutNg.Core.Control;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;

namespace WinNutNg.App.ViewModels;

public sealed partial class VariableRow(string name) : ObservableObject
{
    public string Name { get; } = name;

    [ObservableProperty]
    private string _value = string.Empty;

    [ObservableProperty]
    private string _description = string.Empty;

    /// <summary>What the UPS accepts for this variable, if clients may change it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWritable))]
    private WritableVariable? _writable;

    public bool IsWritable => Writable is not null;
}

/// <summary>Live list of every variable the UPS reports, with server-side descriptions.</summary>
public sealed partial class VariablesViewModel : ObservableObject
{
    private readonly Dictionary<string, VariableRow> _byName = new(StringComparer.Ordinal);

    private readonly IUpsEngine _engine;

    public VariablesViewModel(UpsViewModel ups, IUpsEngine engine)
    {
        Ups = ups;
        _engine = engine;
        View = CollectionViewSource.GetDefaultView(Rows);
        View.SortDescriptions.Add(new SortDescription(nameof(VariableRow.Name), ListSortDirection.Ascending));
        View.Filter = o => o is VariableRow r && (string.IsNullOrWhiteSpace(Filter)
            || r.Name.Contains(Filter, StringComparison.OrdinalIgnoreCase)
            || r.Value.Contains(Filter, StringComparison.OrdinalIgnoreCase)
            || r.Description.Contains(Filter, StringComparison.OrdinalIgnoreCase));
        Update(ups.Snapshot);
    }

    public UpsViewModel Ups { get; }

    public ObservableCollection<VariableRow> Rows { get; } = [];

    public ICollectionView View { get; }

    [ObservableProperty]
    private string _filter = string.Empty;

    [ObservableProperty]
    private bool _isLoadingDescriptions;

    public string CountText => WritableCount > 0
        ? Localization.Loc.Format("Variables_CountWritable", Rows.Count, WritableCount)
        : Localization.Loc.Format("Variables_Count", Rows.Count);

    public IUpsEngine Engine => _engine;

    partial void OnWritableCountChanged(int value) => OnPropertyChanged(nameof(CountText));

    partial void OnFilterChanged(string value) => View.Refresh();

    public void Update(UpsSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return;
        }

        foreach (var (name, value) in snapshot.Variables)
        {
            if (_byName.TryGetValue(name, out var row))
            {
                row.Value = value;
            }
            else
            {
                row = new VariableRow(name) { Value = value, Writable = _writable.GetValueOrDefault(name) };
                _byName[name] = row;
                Rows.Add(row);
            }
        }

        foreach (var gone in _byName.Keys.Where(k => !snapshot.Variables.ContainsKey(k)).ToList())
        {
            Rows.Remove(_byName[gone]);
            _byName.Remove(gone);
        }

        OnPropertyChanged(nameof(CountText));
    }

    /// <summary>The variables the UPS lets clients change, by name, also for rows that appear later.</summary>
    private Dictionary<string, WritableVariable> _writable = new(StringComparer.Ordinal);

    [ObservableProperty]
    private int _writableCount;

    /// <summary>Asks the server which variables can be changed, and marks their rows.</summary>
    public async Task LoadWritableAsync()
    {
        if (!Ups.IsConnected)
        {
            return;
        }

        try
        {
            _writable = (await _engine.ListWritableAsync(Ups.Profile.Id)).ToDictionary(w => w.Name, StringComparer.Ordinal);
            foreach (var row in Rows)
            {
                row.Writable = _writable.GetValueOrDefault(row.Name);
            }

            WritableCount = _writable.Count;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException or System.Net.Sockets.SocketException
                                       or System.Security.Authentication.AuthenticationException or WinNutNg.Nut.NutException
                                       or WinNutNg.Core.Remote.ServiceRequestException)
        {
            // Changing values is extra; the list still shows them.
        }
    }

    public async Task LoadDescriptionsAsync()
    {
        if (!Ups.IsConnected)
        {
            return;
        }

        IsLoadingDescriptions = true;
        try
        {
            var missing = Rows.Where(r => r.Description.Length == 0).Select(r => r.Name).ToList();
            var descriptions = await _engine.GetDescriptionsAsync(Ups.Profile.Id, missing);
            foreach (var (name, description) in descriptions)
            {
                if (_byName.TryGetValue(name, out var row) && description != "Description unavailable")
                {
                    row.Description = description;
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException)
        {
            // Connection dropped meanwhile; descriptions are optional.
        }
        finally
        {
            IsLoadingDescriptions = false;
        }
    }

    public static string ToTsv(IEnumerable<VariableRow> rows)
    {
        var sb = new StringBuilder();
        foreach (var r in rows)
        {
            sb.Append(r.Name).Append('\t').Append(r.Value).Append('\t').AppendLine(r.Description);
        }

        return sb.ToString();
    }

    public string ToCsv()
    {
        static string Q(string s) => "\"" + s.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        var sb = new StringBuilder("name,value,description").AppendLine();
        foreach (var r in View.Cast<VariableRow>())
        {
            sb.Append(Q(r.Name)).Append(',').Append(Q(r.Value)).Append(',').AppendLine(Q(r.Description));
        }

        return sb.ToString();
    }

    [RelayCommand]
    private Task RefreshDescriptionsAsync() => LoadDescriptionsAsync();
}

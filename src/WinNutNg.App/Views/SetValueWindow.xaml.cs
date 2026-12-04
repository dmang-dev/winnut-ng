using System.Windows;
using System.Windows.Media;
using WinNutNg.App.Localization;
using WinNutNg.App.Services;
using WinNutNg.App.ViewModels;
using WinNutNg.Core.Control;
using WinNutNg.Core.Engine;
using WinNutNg.Nut;

namespace WinNutNg.App.Views;

/// <summary>Changes one writable variable on the UPS, with a box or a list that fits its type.</summary>
public partial class SetValueWindow : Window
{
    private readonly UpsViewModel _ups;
    private readonly IUpsEngine _engine;
    private readonly WritableVariable _variable;
    private bool _busy;

    private SetValueWindow(UpsViewModel ups, IUpsEngine engine, WritableVariable variable)
    {
        InitializeComponent();
        _ups = ups;
        _engine = engine;
        _variable = variable;
        Title = Loc.Format("SetValue_Title", variable.Name);
        NameText.Text = variable.Name;
        DescriptionText.Text = variable.Description ?? string.Empty;
        DescriptionText.Visibility = string.IsNullOrWhiteSpace(variable.Description) ? Visibility.Collapsed : Visibility.Visible;
        NowText.Text = Loc.Format("SetValue_Now", variable.Value);
        LoginText.Text = ControlSession.Describe(ups.Profile);

        if (variable.Kind == VariableKind.Choice && variable.Choices.Count > 0)
        {
            ValueInput.Visibility = Visibility.Collapsed;
            ChoiceInput.Visibility = Visibility.Visible;
            ChoiceInput.ItemsSource = variable.Choices;
            ChoiceInput.SelectedItem = variable.Choices.Contains(variable.Value) ? variable.Value : null;
        }
        else
        {
            ValueInput.Text = variable.Value;
            if (variable.MaxLength is { } max)
            {
                ValueInput.MaxLength = max;
            }
        }

        HintText.Text = variable switch
        {
            { Kind: VariableKind.Range, Ranges.Count: > 0 } => Loc.Format("SetValue_Allowed", Ranges(variable)),
            { Kind: VariableKind.Text, MaxLength: { } length } => Loc.Format("SetValue_MaxLength", length),
            { Kind: VariableKind.Number or VariableKind.Range } => Loc.Get("SetValue_Number"),
            _ => string.Empty,
        };
        HintText.Visibility = HintText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) =>
        {
            if (ValueInput.IsVisible)
            {
                ValueInput.Focus();
                ValueInput.SelectAll();
            }
            else
            {
                ChoiceInput.Focus();
            }
        };
    }

    /// <summary>The value that was set, if it changed.</summary>
    public string? Changed { get; private set; }

    /// <summary>Shows the window; returns the new value if the UPS took it.</summary>
    public static string? Change(Window owner, UpsViewModel ups, IUpsEngine engine, WritableVariable variable)
    {
        var window = new SetValueWindow(ups, engine, variable) { Owner = owner };
        window.ShowDialog();
        return window.Changed;
    }

    private static string Ranges(WritableVariable v) =>
        string.Join(", ", v.Ranges.Select(r => r.Minimum == r.Maximum ? r.Minimum : Loc.Format("SetValue_Range", r.Minimum, r.Maximum)));

    private string Value => ChoiceInput.IsVisible ? ChoiceInput.SelectedItem as string ?? string.Empty : ValueInput.Text.Trim();

    private void OnInputChanged(object sender, RoutedEventArgs e)
    {
        HintText.ClearValue(System.Windows.Controls.TextBlock.ForegroundProperty);
        ChangeButton.IsEnabled = !_busy && Value.Length > 0 && Value != _variable.Value;
    }

    private void OnChangeLogin(object sender, RoutedEventArgs e)
    {
        if (ControlSession.ChangeLogin(this, _ups.Profile))
        {
            LoginText.Text = ControlSession.Describe(_ups.Profile);
        }
    }

    private async void OnChange(object sender, RoutedEventArgs e)
    {
        var value = Value;
        var problem = UpsControl.CheckValue(_variable, value);
        if (problem != ValueProblem.None)
        {
            var message = problem switch
            {
                ValueProblem.NotANumber => Loc.Get("SetValue_Number"),
                ValueProblem.OutOfRange => Loc.Format("SetValue_Allowed", Ranges(_variable)),
                ValueProblem.TooLong => Loc.Format("SetValue_MaxLength", _variable.MaxLength ?? 0),
                _ => Loc.Get("Control_InvalidValue"),
            };
            if (HintText.IsVisible && HintText.Text == message)
            {
                // The hint already says it: mark it instead of repeating it.
                HintText.Foreground = (Brush)FindResource("CriticalBrush");
                ResultText.Visibility = Visibility.Collapsed;
            }
            else
            {
                Show(ControlState.Failed, message);
            }

            if (ValueInput.IsVisible)
            {
                ValueInput.Focus();
                ValueInput.SelectAll();
            }

            return;
        }

        _busy = true;
        ChangeButton.IsEnabled = false;
        Show(ControlState.Running, Loc.Get("Control_Running"));
        const string permission = "actions = SET";
        try
        {
            var result = await ControlSession.RunAsync(this, _ups.Profile, permission,
                login => _engine.SetVariableAsync(_ups.Profile.Id, _variable.Name, value, login));
            LoginText.Text = ControlSession.Describe(_ups.Profile);
            Show(result.Outcome switch
            {
                ControlOutcome.Succeeded => ControlState.Succeeded,
                ControlOutcome.Sent => ControlState.Sent,
                _ => ControlState.Failed,
            }, ControlSession.Outcome(result, permission));
            if (result.Outcome != ControlOutcome.Failed)
            {
                Changed = value;
                NowText.Text = Loc.Format("SetValue_Now", value);
            }
        }
        finally
        {
            _busy = false;
            OnInputChanged(this, e);
        }
    }

    private void Show(ControlState state, string text)
    {
        ResultText.Text = text;
        ResultText.Visibility = Visibility.Visible;
        ResultText.Foreground = state switch
        {
            ControlState.Succeeded => (Brush)FindResource("SuccessBrush"),
            ControlState.Failed => (Brush)FindResource("CriticalBrush"),
            _ => (Brush)FindResource("TextFillColorSecondaryBrush"),
        };
    }
}

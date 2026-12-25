using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using CurrencyWars.Core;

namespace CurrencyWars.App;

public partial class TermPicker : UserControl
{
    private Choice[] _choices = [];
    private ICollectionView? _view;

    public TermPicker() => InitializeComponent();

    public string[] SelectedTerms => _choices.Where(choice => choice.Selected).Select(choice => choice.Name).ToArray();

    public void SetTerms(IEnumerable<string> terms, IEnumerable<string>? selected = null)
    {
        string[] selection = (selected ?? SelectedTerms).ToArray();
        var selectedNames = selection.Select(ScreenText.Normalize).ToHashSet(StringComparer.Ordinal);
        _choices = OpeningCatalog.Merge(terms, selection).Select(term => new Choice(term)
        {
            Selected = selectedNames.Contains(ScreenText.Normalize(term))
        }).ToArray();
        foreach (var choice in _choices)
        {
            choice.PropertyChanged += (_, _) => UpdateSummary();
        }
        _view = CollectionViewSource.GetDefaultView(_choices);
        _view.Filter = value => value is Choice choice && (Search.Text.Trim().Length == 0
            || choice.Name.Contains(Search.Text.Trim(), StringComparison.OrdinalIgnoreCase));
        Choices.ItemsSource = _view;
        UpdateSummary();
    }

    private void SearchChanged(object sender, TextChangedEventArgs e) => _view?.Refresh();

    private void PickerOpened(object? sender, EventArgs e)
    {
        Search.Clear();
        Search.Focus();
    }

    private void ClearSelected(object sender, RoutedEventArgs e)
    {
        foreach (var choice in _choices)
        {
            choice.Selected = false;
        }

        UpdateSummary();
    }

    private void PickerKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            ClosePicker();
            e.Handled = true;
        }
    }

    private void AcceptSelection(object sender, RoutedEventArgs e) => ClosePicker();

    private void ClosePicker()
    {
        PickerToggle.IsChecked = false;
        PickerToggle.Focus();
    }

    private void UpdateSummary()
    {
        var terms = SelectedTerms;
        Summary.Text = terms.Length == 0 ? "请选择" : string.Join("、", terms);
        PickerToggle.ToolTip = terms.Length == 0 ? null : Summary.Text;
    }

    private sealed class Choice(string name) : INotifyPropertyChanged
    {
        private bool _selected;
        public string Name { get; } = name;
        public bool Selected
        {
            get => _selected;
            set
            {
                if (_selected != value)
                {
                    _selected = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}

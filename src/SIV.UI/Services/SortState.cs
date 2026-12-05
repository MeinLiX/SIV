using CommunityToolkit.Mvvm.ComponentModel;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;

namespace SIV.UI.Services;

public enum SortField
{
    Newest,
    Name,
    Rarity,
    Type,
    Quantity,
    Price,
    [SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "CS2 domain terminology for item wear float value.")]
    Float
}

public enum SortDirection
{
    Ascending,
    Descending
}

public class SortOption
{
    public SortField Field { get; }
    public string Label { get; }

    public SortOption(SortField field, string label)
    {
        Field = field;
        Label = label;
    }

    public override string ToString() => Label;
}

public partial class SortState : ObservableObject
{
    public static readonly ObservableCollection<SortOption> AllOptions =
    [
        new(SortField.Newest, "Newest"),
        new(SortField.Name, "Name"),
        new(SortField.Rarity, "Rarity"),
        new(SortField.Type, "Type"),
        new(SortField.Quantity, "Quantity"),
        new(SortField.Price, "Price"),
        new(SortField.Float, "Float"),
    ];

    [ObservableProperty]
    private SortField _field = SortField.Newest;

    [ObservableProperty]
    private SortDirection _direction = SortDirection.Descending;

    [ObservableProperty]
    private SortOption _selectedOption;

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Bound as an instance property by WinUI XAML {x:Bind}.")]
    public ObservableCollection<SortOption> Options => AllOptions;

    public string DirectionGlyph => Direction == SortDirection.Ascending ? "\uE70E" : "\uE70D";

    public string DisplayText => $"{Field} {(Direction == SortDirection.Ascending ? "↑" : "↓")}";

    public event Action? SortChanged;

    private bool _suppressNotifications;

    public SortState()
    {
        _selectedOption = AllOptions[0];
    }

    partial void OnSelectedOptionChanged(SortOption value)
    {
        if (value is null || _suppressNotifications) return;
        var newField = value.Field;
        if (Field == newField) return;

        _suppressNotifications = true;
        try
        {
            Field = newField;
            Direction = DefaultDirectionFor(newField);
        }
        finally
        {
            _suppressNotifications = false;
        }

        SortChanged?.Invoke();
    }

    public void ToggleDirection()
    {
        Direction = Direction == SortDirection.Ascending ? SortDirection.Descending : SortDirection.Ascending;
    }

    public void Toggle(SortField field)
    {
        _suppressNotifications = true;
        try
        {
            if (Field == field)
            {
                Direction = Direction == SortDirection.Ascending ? SortDirection.Descending : SortDirection.Ascending;
            }
            else
            {
                Field = field;
                Direction = DefaultDirectionFor(field);
            }

            SelectedOption = AllOptions.First(o => o.Field == Field);
        }
        finally
        {
            _suppressNotifications = false;
        }

        SortChanged?.Invoke();
    }

    partial void OnFieldChanged(SortField value)
    {
        OnPropertyChanged(nameof(DisplayText));
        if (!_suppressNotifications)
            SortChanged?.Invoke();
    }

    partial void OnDirectionChanged(SortDirection value)
    {
        OnPropertyChanged(nameof(DisplayText));
        OnPropertyChanged(nameof(DirectionGlyph));
        if (!_suppressNotifications)
            SortChanged?.Invoke();
    }

    private static SortDirection DefaultDirectionFor(SortField field) =>
        field is SortField.Newest or SortField.Rarity or SortField.Price or SortField.Quantity
            ? SortDirection.Descending
            : SortDirection.Ascending;
}

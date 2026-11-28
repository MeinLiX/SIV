using SIV.UI.Services;
using Xunit;

namespace SIV.Tests.UI;

public class SortStateTests
{
    [Fact]
    public void Defaults_AreNewestDescending()
    {
        var state = new SortState();

        Assert.Equal(SortField.Newest, state.Field);
        Assert.Equal(SortDirection.Descending, state.Direction);
        Assert.Equal(SortField.Newest, state.SelectedOption.Field);
        Assert.Equal("\uE70D", state.DirectionGlyph);
        Assert.Equal("Newest ↓", state.DisplayText);
    }

    [Fact]
    public void Toggle_SameField_FlipsDirectionAndNotifiesDependentProperties()
    {
        var state = new SortState();
        var changed = new List<string?>();
        state.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        state.Toggle(SortField.Newest);

        Assert.Equal(SortField.Newest, state.Field);
        Assert.Equal(SortDirection.Ascending, state.Direction);
        Assert.Equal("\uE70E", state.DirectionGlyph);
        Assert.Equal("Newest ↑", state.DisplayText);
        Assert.Contains(nameof(SortState.Direction), changed);
        Assert.Contains(nameof(SortState.DisplayText), changed);
        Assert.Contains(nameof(SortState.DirectionGlyph), changed);
    }

    [Theory]
    [InlineData(SortField.Newest, SortDirection.Descending)]
    [InlineData(SortField.Rarity, SortDirection.Descending)]
    [InlineData(SortField.Price, SortDirection.Descending)]
    [InlineData(SortField.Quantity, SortDirection.Descending)]
    [InlineData(SortField.Name, SortDirection.Ascending)]
    [InlineData(SortField.Type, SortDirection.Ascending)]
    [InlineData(SortField.Float, SortDirection.Ascending)]
    public void Toggle_DifferentField_UsesExpectedDefaultDirectionAndSyncsSelectedOption(
        SortField target, SortDirection expectedDirection)
    {
        var state = new SortState();
        if (target == SortField.Newest)
            state.Toggle(SortField.Name); // move away first so switching to Newest is a change

        state.Toggle(target);

        Assert.Equal(target, state.Field);
        Assert.Equal(expectedDirection, state.Direction);
        Assert.Equal(target, state.SelectedOption.Field);
    }

    [Fact]
    public void SelectedOption_WhenChanged_UpdatesFieldAndDefaultDirection()
    {
        var state = new SortState();
        var priceOption = SortState.AllOptions.First(o => o.Field == SortField.Price);
        var nameOption = SortState.AllOptions.First(o => o.Field == SortField.Name);

        state.SelectedOption = nameOption;
        Assert.Equal(SortField.Name, state.Field);
        Assert.Equal(SortDirection.Ascending, state.Direction);

        state.SelectedOption = priceOption;
        Assert.Equal(SortField.Price, state.Field);
        Assert.Equal(SortDirection.Descending, state.Direction);
    }

    [Fact]
    public void ToggleDirection_FlipsBetweenAscendingAndDescending()
    {
        var state = new SortState();
        state.ToggleDirection();
        Assert.Equal(SortDirection.Ascending, state.Direction);
        state.ToggleDirection();
        Assert.Equal(SortDirection.Descending, state.Direction);
    }
}

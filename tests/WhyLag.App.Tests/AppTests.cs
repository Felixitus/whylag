using System.Windows.Input;
using WhyLag.Core;

namespace WhyLag.App.Tests;

public class HotkeyTests
{
    [Theory]
    [InlineData("Ctrl+Alt+L", Key.L, HotkeyGesture.ModControl | HotkeyGesture.ModAlt)]
    [InlineData("Ctrl+Alt+1", Key.D1, HotkeyGesture.ModControl | HotkeyGesture.ModAlt)]
    [InlineData("strg+shift+F12", Key.F12, HotkeyGesture.ModControl | HotkeyGesture.ModShift)]
    [InlineData("Win+Alt+D5", Key.D5, HotkeyGesture.ModWin | HotkeyGesture.ModAlt)]
    public void Valid_gestures(string gesture, Key key, uint modifiers)
    {
        Assert.True(HotkeyGesture.TryParse(gesture, out var m, out var k));
        Assert.Equal((key, modifiers), (k, m));
    }

    [Theory]
    [InlineData("L")] // no modifier
    [InlineData("Ctrl+Alt")] // no key
    [InlineData("Ctrl+44")] // a number is not a key name
    [InlineData("Ctrl+A+B")] // two keys
    [InlineData("Ctrl+Nonsense")]
    [InlineData("Ctrl+LeftShift")]
    public void Invalid_gestures(string gesture) => Assert.False(HotkeyGesture.TryParse(gesture, out _, out _));

    [Theory]
    [InlineData(ModifierKeys.Control | ModifierKeys.Alt, Key.L, "Ctrl+Alt+L")]
    [InlineData(ModifierKeys.Control | ModifierKeys.Shift, Key.D1, "Ctrl+Shift+1")]
    [InlineData(ModifierKeys.Windows | ModifierKeys.Alt, Key.F9, "Alt+Win+F9")]
    public void Pressed_keys_become_a_gesture_that_parses_again(ModifierKeys modifiers, Key key, string expected)
    {
        var text = HotkeyGesture.Format(modifiers, key);
        Assert.Equal(expected, text);
        Assert.True(HotkeyGesture.TryParse(text!, out _, out var parsed));
        Assert.Equal(key, parsed);
    }

    [Theory]
    [InlineData(ModifierKeys.Control, Key.LeftCtrl)] // still holding modifiers
    [InlineData(ModifierKeys.None, Key.L)] // no modifier
    public void Incomplete_presses_give_nothing(ModifierKeys modifiers, Key key) => Assert.Null(HotkeyGesture.Format(modifiers, key));
}

public class GroupingTests
{
    private static readonly DateTime Day = new(2026, 12, 1, 20, 0, 0);

    private static IncidentListItem Item(string id, int minutesAgo, string headline = "delay", bool automatic = true, bool pinned = false) =>
        new(id, "", "", headline, FindingCategory.Network, "", "", "", Day.AddMinutes(-minutesAgo), automatic, "today", pinned);

    [Fact]
    public void Repeats_within_an_hour_become_one_entry()
    {
        var result = IncidentGrouping.Apply([Item("a", 0), Item("b", 20), Item("c", 70), Item("d", 200)], enabled: true);
        Assert.Equal(["b", "c"], result[0].Members);
        Assert.Equal([false, true, true, false], result.Select(i => i.Hidden));
        Assert.Empty(result[3].Members); // more than an hour after the previous member
    }

    [Fact]
    public void Stutters_with_different_values_group_by_cause_and_count_their_repeats()
    {
        // "a frame took 108 ms" and "... 104 ms": the same problem in the same game.
        var result = IncidentGrouping.Apply(
            [Item("a", 0, headline: "ARK stuttered: 108 ms") with { CauseKey = "frames.stutter|ARK|ARK", Repeats = 2 },
             Item("b", 30, headline: "ARK stuttered: 104 ms") with { CauseKey = "frames.stutter|ARK|ARK", Repeats = 3 },
             Item("c", 40, headline: "CS2 stuttered: 104 ms") with { CauseKey = "frames.stutter|cs2|cs2" }],
            enabled: true);
        Assert.Equal(["b"], result[0].Members);
        Assert.Equal(7, result[0].Count); // 1 + 2 repeats, and b with its 3 repeats
        Assert.False(result[2].Hidden);
        Assert.Equal(3, IncidentGrouping.Apply([Item("a", 0) with { Repeats = 2 }], enabled: false)[0].Count);
    }

    [Fact]
    public void Different_causes_hotkey_reports_and_kept_incidents_stay_separate()
    {
        var result = IncidentGrouping.Apply(
            [Item("a", 0), Item("b", 5, headline: "cpu"), Item("c", 10), Item("d", 15, automatic: false), Item("e", 20, pinned: true), Item("f", 25)],
            enabled: true);
        Assert.All(result.Where(i => i.Id is "b" or "d" or "e"), i => Assert.False(i.Hidden));
        Assert.Equal(["c", "f"], result[0].Members); // the same cause, also with others in between
    }

    [Fact]
    public void Turned_off_everything_is_shown()
    {
        var grouped = IncidentGrouping.Apply([Item("a", 0), Item("b", 5)], enabled: true);
        var result = IncidentGrouping.Apply(grouped, enabled: false);
        Assert.All(result, i => Assert.False(i.Hidden));
        Assert.All(result, i => Assert.Empty(i.Members));
    }
}

using DeltaTor.App.Controls;
using DeltaTor.Core;

namespace DeltaTor.App;

/// <summary>
/// The startup language picker (Android LanguagePickerDialog): English,
/// Russian and Persian, each offered in its own script.
///
/// Nothing but the three choices. It used to carry a heading and a hint per
/// script, but each language is already offered in its own script --
/// "English", "Русский", "فارسی" -- so the choices name themselves, and the
/// extra lines were read as instructions for a decision that only has three
/// answers.
///
/// Shown when no language is stored, which covers a fresh install and an
/// update of an install that predates the preference — the same condition on
/// both platforms. It cannot be dismissed without a choice: the warm-up screen
/// and the notices that follow are worded from the answer, and a default nobody
/// picked would be the wrong one for the user who needs the picker at all.
///
/// Built on <see cref="CardForm"/>, which owns the card shape, fill, clip and the
/// removal of the system frame.
/// </summary>
public sealed class LanguageDialog : CardForm
{
    private const int DialogWidth = 380;
    // The app mark sits at (Pad, Pad, AppMarkSize, AppMarkSize), so the first
    // pill starts below it to avoid overlap.
    private const int ButtonsTop = Pad + CardForm.AppMarkSize + 10;

    private readonly GradientPill _english;
    private readonly GradientPill _russian;
    private readonly GradientPill _persian;

    /// <summary>The code picked, empty until one of the buttons is pressed.</summary>
    public string Selected { get; private set; } = "";

    public LanguageDialog()
    {
        // A top-level picker: nothing owns it yet, so it centres on the screen.
        StartPosition = FormStartPosition.CenterScreen;

        _english = MakeButton("English", 0);
        _russian = MakeButton("Русский", 1);
        _persian = MakeButton("فارسی", 2);
        _english.Clicked += (_, _) => Pick(Config.LanguageEnglish);
        _russian.Clicked += (_, _) => Pick(Config.LanguageRussian);
        _persian.Clicked += (_, _) => Pick(Config.LanguagePersian);

        // Children of the form: GradientPill's transparent corners ask the
        // parent to paint, and this form paints the card.
        Controls.Add(_english);
        Controls.Add(_russian);
        Controls.Add(_persian);

        // No close action, and Alt+F4 must not get around that either: while
        // nothing is picked there is no answer to store and nothing to word.
        FormClosing += (_, e) =>
        {
            if (Selected.Length == 0) e.Cancel = true;
        };

        LayoutButtons();
        // Three full-width pills stacked: the bottom of the last one is the
        // content height (ButtonsTop + 3 rows and the two gaps between them).
        FinishLayout(DialogWidth, ButtonsTop + ButtonHeight * 3 + ButtonGap * 2);
    }

    private static GradientPill MakeButton(string label, int tabIndex) => new()
    {
        Label = label,
        Filled = false,
        Radius = 13,
        TabIndex = tabIndex,
        AccessibleName = label,
        Height = ButtonHeight,
        // No hairline around the choices: the user reads it as a stray light
        // box around the label, not as part of the button.
        ShowBorder = false
    };

    private void Pick(string code)
    {
        Selected = code;
        Config.Language = code;
        Close();
    }

    private void LayoutButtons()
    {
        var width = Width > 0 ? Width : DialogWidth;
        var y = ButtonsTop;
        foreach (var pill in new[] { _english, _russian, _persian })
        {
            PlaceFull(pill, y, width);
            y += ButtonHeight + ButtonGap;
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        // Base Form construction can raise OnResize before the buttons exist.
        if (_english is null) return;
        LayoutButtons();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        // Put the keyboard on the first choice so Space/Enter alone are enough.
        _english.Focus();
    }

    protected override void PaintCard(Graphics g)
    {
        // Three full-width pills and nothing else: the choices are written in
        // their own scripts, so they need no heading above them.
    }
}
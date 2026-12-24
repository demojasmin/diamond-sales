using System.Windows;
using System.Windows.Controls;

namespace DiamondDesktop;

/// <summary>
/// One field on a small form: a label, a starting value, and whether it takes numbers.
/// Options turns it into a drop-down (Value is the chosen item); Toggle into a tick box whose value
/// is "true" or "false"; ReadOnly shows the value without letting it change.
/// Items with PickerStyle is the app's own picker (GradePicker, SizePicker): the same template,
/// type-to-search and item look as Sales entry. Its value is the chosen item's index, "-1" if none.
/// </summary>
public sealed record MasterField(string Label, string Value = "", bool Numeric = false,
                                   int MaxLength = 80, string[]? Options = null,
                                   bool Toggle = false, bool ReadOnly = false,
                                   bool Multiline = false,
                                   System.Collections.IEnumerable? Items = null, string? PickerStyle = null);

/// <summary>
/// Master data's copy of AppFormDialog, with drop-downs, tick boxes, read-only fields and a
/// view-only mode. A copy so the shared dialog other pages use stays exactly as it was.
///
/// A modal that collects a few values and will not close until they pass the caller's own check.
///
/// AppDialog reports; this one asks. It deliberately does no validating of its own — the caller
/// hands in a delegate, so the rules stay in one place and cannot drift away from the inline path
/// they replaced.
/// </summary>
public partial class MasterFormDialog : Window
{
    private readonly List<Func<string>> _values = [];
    private readonly List<Control> _inputs = [];
    private readonly List<ComboBox> _pickers = [];
    private Func<string[], string?>? _validate;
    private string[]? _result;

    private MasterFormDialog() => InitializeComponent();

    /// <summary>
    /// Shows the form. Returns the entered values, or null if the user cancelled.
    /// <paramref name="validate"/> returns an error to show, or null to accept and close.
    /// </summary>
    public static string[]? Show(Window owner, string title, string headline, string? subhead,
                                 IEnumerable<MasterField> fields,
                                 Func<string[], string?> validate, string primaryText,
                                 bool viewOnly = false, Action<ComboBox[]>? wirePickers = null)
    {
        var d = new MasterFormDialog { Owner = owner, Title = title, _validate = validate };
        d.Headline.Text = headline;
        d.Subhead.Text = subhead ?? "";
        d.Subhead.Visibility = string.IsNullOrWhiteSpace(subhead)
            ? Visibility.Collapsed : Visibility.Visible;
        d.PrimaryButton.Content = primaryText;
        if (viewOnly)
        {
            // A record opened to look at, not to change: every field reads only and the one
            // button left closes it.
            d.PrimaryButton.Visibility = Visibility.Collapsed;
            d.PrimaryButton.IsDefault = false;
            d.CancelButton.Content = "Close";
            d.CancelButton.IsDefault = true;
        }

        foreach (var f in fields)
        {
            var label = new TextBlock { Text = f.Label.ToUpperInvariant() };
            label.SetResourceReference(StyleProperty, "FormLabel");
            bool locked = viewOnly || f.ReadOnly;

            if (f.Toggle)
            {
                var check = new CheckBox
                {
                    Content = f.Label, IsChecked = f.Value == "true", IsEnabled = !locked,
                    Margin = new Thickness(0, 2, 0, 16),
                };
                check.SetResourceReference(StyleProperty, "FieldCheckBox");
                d.Fields.Children.Add(check);
                d._values.Add(() => check.IsChecked == true ? "true" : "false");
                if (!locked) d._inputs.Add(check);
                continue;
            }

            if (f.Items is { } items && !locked)
            {
                var picker = new ComboBox { ItemsSource = items, Margin = new Thickness(0, 0, 0, 14) };
                picker.SetResourceReference(StyleProperty, f.PickerStyle ?? "AppComboBox");
                d.Fields.Children.Add(label);
                d.Fields.Children.Add(picker);
                d._values.Add(() => picker.SelectedIndex.ToString());
                d._inputs.Add(picker);
                d._pickers.Add(picker);
                continue;
            }

            if (f.Options is { } options && !locked)
            {
                var combo = new ComboBox
                {
                    ItemsSource = options, SelectedItem = options.Contains(f.Value) ? f.Value : null,
                    Margin = new Thickness(0, 0, 0, 14),
                };
                combo.SetResourceReference(StyleProperty, "AppComboBox");
                // The item look every dropdown on the main window gets from its implicit style.
                // This is a separate window, so it has to be asked for.
                combo.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "FieldComboBoxItem");
                d.Fields.Children.Add(label);
                d.Fields.Children.Add(combo);
                d._values.Add(() => combo.SelectedItem as string ?? "");
                d._inputs.Add(combo);
                continue;
            }

            var box = new TextBox { Text = f.Value, MaxLength = f.MaxLength, Margin = new Thickness(0, 0, 0, 14) };
            box.SetResourceReference(StyleProperty, f.Numeric ? "FormNumeric" : "FormInput");

            // EVERY FIELD IN THIS FORM READS FROM THE LEFT, numbers included.
            //
            // FormNumeric right-aligns, which is right in a GRID -- a column of figures lines up on
            // its decimal point and can be compared down the page. A form has no column: "Add a
            // broker" put the name hard against the left edge and the default % hard against the
            // right, two fields of the same width with their contents at opposite ends, and the
            // eye has to travel to find the second value. Terms (days) on "Add a buyer" read the
            // same way.
            //
            // Set here rather than on FormNumeric, because that style is also worn by the price box
            // on Master data, which IS in a column of figures and should stay as it is.
            if (f.Numeric) box.HorizontalContentAlignment = HorizontalAlignment.Left;
            if (f.Multiline)
            {
                box.TextWrapping = TextWrapping.Wrap;
                box.MinHeight = 60;
                box.VerticalContentAlignment = VerticalAlignment.Top;
            }
            if (locked)
            {
                box.IsReadOnly = true;
                box.Opacity = 0.75;
            }

            d.Fields.Children.Add(label);
            d.Fields.Children.Add(box);
            d._values.Add(() => box.Text.Trim());
            if (!locked) d._inputs.Add(box);
        }

        // The caller links pickers together, e.g. sizes narrowing to the chosen grade.
        wirePickers?.Invoke([.. d._pickers]);

        // Focus the first field, not the button: the user opened this to type.
        //
        // FOCUSED, NOT SELECTED. SelectAll painted the value in a blue block, so "Manage user"
        // opened with the role reading as something the app had picked out and was about to
        // replace -- on a form whose other two fields are an active flag and a password, that is
        // the wrong thing to imply. The caret goes to the end instead, which is the same rule the
        // pickers follow: arriving in a field is not choosing anything.
        //
        // What SelectAll was doing -- making the first keystroke replace the value -- is not worth
        // it here. These are short values somebody is CORRECTING, not searching, and a blind
        // replace is how "owner" becomes "o".
        d.Loaded += (_, _) =>
        {
            if (d._inputs.FirstOrDefault() is not { } first) { d.CancelButton.Focus(); return; }
            first.Focus();
            if (first is TextBox t) t.CaretIndex = t.Text.Length;
        };

        d.ShowDialog();
        return d._result;
    }

    private void Primary_Click(object sender, RoutedEventArgs e)
    {
        var values = _values.Select(v => v()).ToArray();
        string? problem = _validate?.Invoke(values);

        if (problem is not null)
        {
            // Stay open. Closing on a bad value and reporting it behind the dialog would make the
            // user reopen the form and retype everything.
            ErrorText.Text = problem;
            ErrorBox.Visibility = Visibility.Visible;
            _inputs.FirstOrDefault()?.Focus();
            return;
        }

        _result = values;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
}

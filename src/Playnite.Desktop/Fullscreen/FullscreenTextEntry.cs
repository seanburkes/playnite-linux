using System.Globalization;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Playnite.Platform.Linux;

namespace Playnite.Desktop.Fullscreen;

/// <summary>
/// A controller-friendly text entry surface with a native text box and an on-screen
/// keyboard. The native path keeps physical keyboard and IME editing working while the
/// key grid gives D-pad users the same field.
/// </summary>
public sealed partial class FullscreenTextEntry : UserControl
{
    private const string LetterKeys = "abcdefghijklmnopqrstuvwxyz0123456789";
    private const string DefaultMessage = "Type with the D-pad or a keyboard.";

    private readonly List<Button> letterKeys = [];
    private bool capsEnabled;
    private bool normalizing;
    private string openingValue = "";
    private Control? returnFocus;

    public FullscreenTextEntry()
    {
        AvaloniaXamlLoader.Load(this);
        foreach (var key in LetterKeys)
        {
            var button = new Button { Content = key.ToString(), Tag = key.ToString() };
            AutomationProperties.SetName(button, $"Insert {key}");
            button.Click += (_, _) => Insert(button.Content as string);
            Keys.Children.Add(button);
            if (char.IsAsciiLetter(key))
            {
                letterKeys.Add(button);
            }
        }

        Input.TextChanged += OnInputTextChanged;
        Input.KeyDown += OnInputKeyDown;
        AddHandler(TextInputEvent, OnTextInput, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnEntryKeyDown, RoutingStrategies.Tunnel);
    }

    /// <summary>Raised when the user applies the field after closing it.</summary>
    public event EventHandler<FullscreenTextEntrySubmittedEventArgs>? Submitted;

    /// <summary>Raised when the user cancels the field after it is closed and the invoker is focused.</summary>
    public event EventHandler? Cancelled;

    /// <summary>Gets or sets the current text. The setter applies the field bounds.</summary>
    public string Value
    {
        get => Input.Text ?? "";
        set => SetText(value);
    }

    /// <summary>Gets or sets the hint shown while the field is empty.</summary>
    public string Placeholder
    {
        get => Input.PlaceholderText ?? "";
        set => Input.PlaceholderText = value;
    }

    /// <summary>Gets or sets the help line under the title.</summary>
    public string Message
    {
        get => HelpText.Text ?? "";
        set => HelpText.Text = value;
    }

    /// <summary>Gets or sets whether opening the field focuses the native text box.</summary>
    public bool FocusInputOnOpen { get; set; }

    /// <summary>
    /// Gets or sets the maximum number of text elements (grapheme clusters) kept in the
    /// field. A value of zero or less means no limit.
    /// </summary>
    public int MaxLength { get; set; }

    /// <summary>
    /// Gets or sets an optional filter for one text element. Rejected elements are dropped
    /// without splitting surrogate pairs or combining sequences.
    /// </summary>
    public Func<string, bool>? CharacterPolicy { get; set; }

    /// <summary>Gets or sets the small heading above the field.</summary>
    public string Title
    {
        get => TitleText.Text ?? "";
        set => TitleText.Text = value;
    }

    /// <summary>Gets or sets the label of the apply action.</summary>
    public string ApplyLabel
    {
        get => ApplyKey.Content as string ?? "";
        set
        {
            ApplyKey.Content = value;
            AutomationProperties.SetName(ApplyKey, value);
        }
    }

    /// <summary>Gets or sets the label of the cancel action.</summary>
    public string CancelLabel
    {
        get => CancelKey.Content as string ?? "";
        set
        {
            CancelKey.Content = value;
            AutomationProperties.SetName(CancelKey, value);
        }
    }

    /// <summary>Gets whether the entry currently owns input.</summary>
    public bool IsOpen { get; private set; }

    /// <summary>Gets the control focused after submit or cancel.</summary>
    public Control? ReturnFocus => returnFocus;

    internal TextBox Input => this.FindControl<TextBox>("EntryInput")!;

    internal UniformGrid Keys => this.FindControl<UniformGrid>("EntryKeys")!;

    internal Button CapsKey => this.FindControl<Button>("EntryCapsButton")!;

    internal Button SpaceKey => this.FindControl<Button>("EntrySpaceButton")!;

    internal Button BackspaceKey => this.FindControl<Button>("EntryBackspaceButton")!;

    internal Button ClearKey => this.FindControl<Button>("EntryClearButton")!;

    internal Button ApplyKey => this.FindControl<Button>("EntryApplyButton")!;

    internal Button CancelKey => this.FindControl<Button>("EntryCancelButton")!;

    internal Button DashKey => this.FindControl<Button>("EntryDashButton")!;

    internal Button ApostropheKey => this.FindControl<Button>("EntryApostropheButton")!;

    internal Button ColonKey => this.FindControl<Button>("EntryColonButton")!;

    private TextBlock TitleText => this.FindControl<TextBlock>("EntryTitle")!;

    private TextBlock HelpText => this.FindControl<TextBlock>("EntryHelp")!;

    /// <summary>Opens the field with an explicit starting value and focus-return target.</summary>
    public void Open(string? initialValue, Control? invoker)
    {
        openingValue = Normalize(initialValue);
        returnFocus = invoker;
        SetText(openingValue);
        SetCaps(false);
        Message = DefaultMessage;
        IsOpen = true;
        IsVisible = true;
        UpdateLayout();
        if (FocusInputOnOpen)
        {
            Input.Focus(NavigationMethod.Directional);
        }
        else
        {
            FocusFirstKey();
        }
    }

    /// <summary>Applies the current value, closes the field, and restores focus to the invoker.</summary>
    public void Submit()
    {
        if (!IsOpen || !ApplyKey.IsEnabled)
        {
            return;
        }

        var submitted = Normalize(Value);
        SetText(submitted);
        CloseCore();
        FocusReturn();
        Submitted?.Invoke(this, new FullscreenTextEntrySubmittedEventArgs(submitted));
    }

    /// <summary>Discards the edit, closes the field, and restores focus to the invoker.</summary>
    public void Cancel()
    {
        if (!IsOpen)
        {
            return;
        }

        SetText(openingValue);
        CloseCore();
        FocusReturn();
        Cancelled?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Closes the field without applying it. Optionally restores the invoker focus.</summary>
    public void Close(bool restoreFocus = false)
    {
        if (!IsOpen)
        {
            return;
        }

        SetText(openingValue);
        CloseCore();
        if (restoreFocus)
        {
            FocusReturn();
        }
    }

    /// <summary>Handles one controller direction or accept action for the open field.</summary>
    public void Navigate(GamepadButton button)
    {
        if (!IsOpen)
        {
            return;
        }

        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (button == GamepadButton.Accept)
        {
            if (focused is Button { IsEnabled: true } action)
            {
                action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            else if (ReferenceEquals(focused, Input))
            {
                Submit();
            }

            return;
        }

        Control[] keys = [.. Keys.Children];
        Control[] actions = [SpaceKey, BackspaceKey, ClearKey, ApplyKey, CancelKey];
        Control[] symbols = [CapsKey, DashKey, ApostropheKey, ColonKey];
        if (button == GamepadButton.Up && focused is Control keyFocus
            && Array.IndexOf(keys, keyFocus) is >= 0 and < 10)
        {
            // Reach the native field from the top key row so a physical keyboard or IME
            // can compose directly while the controller keyboard stays available.
            Input.Focus(NavigationMethod.Directional);
            return;
        }

        if (button is GamepadButton.Up or GamepadButton.Down && focused is Control current)
        {
            var (from, to) = button == GamepadButton.Down ? (actions, symbols) : (symbols, actions);
            var rowIndex = Array.IndexOf(from, current);
            if (rowIndex >= 0)
            {
                to[Math.Min(rowIndex, to.Length - 1)].Focus(NavigationMethod.Directional);
                return;
            }
        }

        MoveFocus([.. keys, .. actions, .. symbols], focused, button, 10);
    }

    /// <summary>Appends one or more text elements, applying the field bounds.</summary>
    public void Insert(string? text)
    {
        if (!IsOpen || string.IsNullOrEmpty(text))
        {
            return;
        }

        SetText(Value + text);
    }

    /// <summary>Removes one complete text element, preserving surrogate pairs and combining marks.</summary>
    public void Backspace()
    {
        var value = Value;
        var elements = StringInfo.ParseCombiningCharacters(value);
        if (elements.Length > 0)
        {
            SetText(value[..elements[^1]]);
        }
    }

    /// <summary>Removes every character in the field.</summary>
    public void Clear() => SetText("");

    private void FocusFirstKey() =>
        Keys.Children.OfType<Button>().FirstOrDefault(button => button.IsEnabled)
            ?.Focus(NavigationMethod.Directional);

    private void FocusReturn()
    {
        if (returnFocus is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } target)
        {
            target.Focus();
        }
    }

    private void CloseCore()
    {
        IsOpen = false;
        IsVisible = false;
    }

    private void SetText(string? text)
    {
        var normalized = Normalize(text);
        if (string.Equals(Input.Text, normalized, StringComparison.Ordinal))
        {
            return;
        }

        normalizing = true;
        try
        {
            Input.Text = normalized;
            Input.CaretIndex = normalized.Length;
        }
        finally
        {
            normalizing = false;
        }
    }

    private string Normalize(string? text)
    {
        text ??= "";
        if (text.Length == 0)
        {
            return "";
        }

        var starts = StringInfo.ParseCombiningCharacters(text);
        if (starts.Length == 0)
        {
            return "";
        }

        var builder = new StringBuilder(text.Length);
        var kept = 0;
        for (var index = 0; index < starts.Length; index++)
        {
            var start = starts[index];
            var length = (index + 1 < starts.Length ? starts[index + 1] : text.Length) - start;
            var element = text.Substring(start, length);
            if (CharacterPolicy is { } policy && !policy(element))
            {
                continue;
            }

            builder.Append(element);
            kept++;
            if (MaxLength > 0 && kept >= MaxLength)
            {
                break;
            }
        }

        return builder.ToString();
    }

    private void OnInputTextChanged(object? sender, TextChangedEventArgs args)
    {
        if (normalizing)
        {
            return;
        }

        var text = Input.Text ?? "";
        var normalized = Normalize(text);
        if (string.Equals(text, normalized, StringComparison.Ordinal))
        {
            return;
        }

        var caret = Input.CaretIndex;
        normalizing = true;
        try
        {
            Input.Text = normalized;
            Input.CaretIndex = Math.Clamp(caret, 0, normalized.Length);
        }
        finally
        {
            normalizing = false;
        }
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs args)
    {
        if (!IsOpen)
        {
            return;
        }

        if (args.Key == Key.Enter)
        {
            args.Handled = true;
            Submit();
        }
        else if (args.Key == Key.Escape)
        {
            args.Handled = true;
            Cancel();
        }
    }

    private void OnEntryKeyDown(object? sender, KeyEventArgs args)
    {
        if (!IsOpen)
        {
            return;
        }

        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (ReferenceEquals(focused, Input))
        {
            return;
        }

        switch (args.Key)
        {
            case Key.Enter when focused is not Button:
                args.Handled = true;
                Submit();
                break;
            case Key.Back:
                args.Handled = true;
                Backspace();
                break;
            case Key.Space when focused is not Button:
                args.Handled = true;
                Insert(" ");
                break;
            case Key.Escape:
                args.Handled = true;
                Cancel();
                break;
        }
    }

    private void OnTextInput(object? sender, TextInputEventArgs args)
    {
        if (!IsOpen || string.IsNullOrEmpty(args.Text)
            || ReferenceEquals(TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement(), Input))
        {
            return;
        }

        Insert(args.Text);
        args.Handled = true;
    }

    private void OnSpace(object? sender, RoutedEventArgs args) => Insert(" ");

    private void OnBackspace(object? sender, RoutedEventArgs args) => Backspace();

    private void OnClear(object? sender, RoutedEventArgs args) => Clear();

    private void OnApply(object? sender, RoutedEventArgs args) => Submit();

    private void OnCancel(object? sender, RoutedEventArgs args) => Cancel();

    private void OnSymbol(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { Content: string symbol })
        {
            Insert(symbol);
        }
    }

    private void OnToggleCaps(object? sender, RoutedEventArgs args) => SetCaps(!capsEnabled);

    private void SetCaps(bool enabled)
    {
        capsEnabled = enabled;
        CapsKey.Content = $"Caps: {(capsEnabled ? "On" : "Off")}";
        AutomationProperties.SetName(CapsKey, (string)CapsKey.Content);
        foreach (var button in letterKeys)
        {
            var key = (string)button.Tag!;
            button.Content = capsEnabled ? key.ToUpperInvariant() : key;
            AutomationProperties.SetName(button, $"Insert {button.Content}");
        }
    }

    private static void MoveFocus(Control[] order, IInputElement? focused, GamepadButton button, int columns = 1)
    {
        var offset = button switch
        {
            GamepadButton.Left => -1,
            GamepadButton.Right => 1,
            GamepadButton.Up => -columns,
            GamepadButton.Down => columns,
            _ => 0,
        };
        if (offset == 0)
        {
            return;
        }

        var index = Array.IndexOf(order, focused as Control);
        var next = index < 0
            ? Array.FindIndex(order, control => control.IsEnabled)
            : Math.Clamp(index + offset, 0, order.Length - 1);
        if (index < 0 && next < 0)
        {
            return;
        }

        while (next >= 0 && next < order.Length && !order[next].IsEnabled)
        {
            next += Math.Sign(offset);
        }

        if (next >= 0 && next < order.Length)
        {
            order[next].Focus(NavigationMethod.Directional);
        }
    }
}

/// <summary>Carries the applied value when a text entry closes through submit.</summary>
public sealed class FullscreenTextEntrySubmittedEventArgs(string value) : EventArgs
{
    /// <summary>Gets the bounded and policy-filtered value that was applied.</summary>
    public string Value { get; } = value;
}

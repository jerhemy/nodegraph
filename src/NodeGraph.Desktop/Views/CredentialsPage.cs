using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using NodeGraph.Abstractions;
using NodeGraph.Runtime;
using NodeGraph.Runtime.Storage;

namespace NodeGraph.Desktop.Views;

/// <summary>
/// Logins and keys that nodes use: a list, and a form to create or edit one. Secrets are encrypted at rest and stay
/// hidden until Show is chosen on one; they can also be replaced or cleared.
/// </summary>
public sealed partial class CredentialsPage : Border
{
    private readonly NodeGraphService _service;
    private readonly StackPanel _list = new() { Spacing = 8 };
    private readonly Border _formHost = new() { Width = 440, Margin = new Thickness(20, 0, 0, 0), IsVisible = false, VerticalAlignment = VerticalAlignment.Top };
    private readonly ContentControl _message = new();
    private IReadOnlyList<CredentialTypeDescriptor> _types = [];
    private IReadOnlyList<CredentialSummary> _credentials = [];
    private string? _editingId;

    public CredentialsPage(NodeGraphService service)
    {
        _service = service;
        var newButton = new Button { Classes = { "primary" }, Content = Icons.Label("plus", "New credential"), VerticalAlignment = VerticalAlignment.Top };
        newButton.Click += (_, _) => OpenNew(null);
        DockPanel.SetDock(newButton, Dock.Right);

        var header = new DockPanel
        {
            Margin = new Thickness(0, 0, 0, 16),
            Children =
            {
                newButton,
                new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        Ui.Text("Credentials", "h1"),
                        Ui.Text("Logins and keys that nodes use. Secrets are encrypted on this computer and stay hidden until you choose Show on one.", "muted"),
                    },
                },
            },
        };

        DockPanel.SetDock(_formHost, Dock.Right);
        var body = new DockPanel { Children = { _formHost, new StackPanel { Spacing = 10, Children = { _message, _list } } } };
        Child = new ScrollViewer
        {
            Content = new StackPanel
            {
                MaxWidth = 1180,
                Margin = new Thickness(32, 24, 32, 48),
                Children = { header, body },
            },
        };
    }

    /// <summary>Raised after a credential is created, changed or deleted (the inspector's pickers refresh).</summary>
    public event Action? Changed;

    /// <summary>Raised when a credential is created, with its summary (the editor can assign it to the node that asked).</summary>
    public event Action<CredentialSummary>? Created;

    public async Task RefreshAsync()
    {
        try
        {
            _types = _service.CredentialTypes();
            _credentials = await _service.ListCredentialsAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            ShowMessage($"Couldn't load credentials: {e.Message}", error: true);
        }

        RenderList();
    }

    /// <summary>Opens the form for a new credential, of <paramref name="type"/> when given.</summary>
    public void OpenNew(string? type)
    {
        _editingId = null;
        RenderList();
        ShowForm(null, type);
    }

    private void Edit(CredentialSummary credential)
    {
        _editingId = credential.Id;
        RenderList();
        ShowForm(credential, null);
    }

    private void CloseForm()
    {
        _editingId = null;
        _formHost.IsVisible = false;
        _formHost.Child = null;
        RenderList();
    }

    private void ShowMessage(string? text, bool error = false)
    {
        if (text is null)
        {
            _message.Content = null;
            return;
        }

        _message.Content = error
            ? new Border { Classes = { "run-error" }, Child = Ui.Text(text) }
            : new Border { Classes = { "notice" }, Child = Ui.Text(text) };
    }

    private string TypeName(string type) => _types.FirstOrDefault(t => t.Type == type)?.DisplayName ?? (type.Length > 0 ? type : "unknown type");

    private static string TypeIcon(string type) =>
        type.StartsWith("ssh.", StringComparison.Ordinal) ? "key-round" : type.EndsWith("bearer", StringComparison.Ordinal) ? "ticket" : "lock";

    private void RenderList()
    {
        _list.Children.Clear();
        if (_credentials.Count == 0)
        {
            var add = new Button { Classes = { "primary" }, Content = Icons.Label("plus", "New credential"), HorizontalAlignment = HorizontalAlignment.Center };
            add.Click += (_, _) => OpenNew(null);
            _list.Children.Add(new Border
            {
                Classes = { "card" },
                Padding = new Thickness(24),
                Child = new StackPanel
                {
                    Spacing = 6,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        new IconView { Icon = "key-round", Size = 28, Classes = { "muted" }, HorizontalAlignment = HorizontalAlignment.Center },
                        new TextBlock { Text = "No credentials yet", FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
                        Ui.Text("Add an SSH key, a username and password, or an API token.", "muted"),
                        add,
                    },
                },
            });
            return;
        }

        foreach (var credential in _credentials)
        {
            _list.Children.Add(Row(credential));
        }
    }

    private Control Row(CredentialSummary c)
    {
        var editable = c.Source == "store";
        var tags = new List<Control> { Ui.Tag(TypeName(c.Type)) };
        if (c.Fields.TryGetValue("username", out var username) && username.Length > 0)
        {
            tags.Add(Ui.Text(username, "muted", "small"));
        }

        var fields = _types.FirstOrDefault(t => t.Type == c.Type)?.Fields;
        foreach (var secret in c.SecretsSet)
        {
            tags.Add(Ui.Tag(fields?.FirstOrDefault(f => f.Name == secret)?.DisplayName ?? secret, "ok", "lock", "Saved and encrypted"));
        }

        if (!editable)
        {
            tags.Add(Ui.Tag("credentials.json", "warn", tip: "Defined in data/credentials.json; edit that file to change it"));
        }

        var name = new TextBlock { Text = c.Name, FontWeight = FontWeight.SemiBold, FontSize = 14 };
        var main = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Children = { name, Ui.Tags(tags) } };

        var used = c.UsedBy.Count == 0 ? "Not used" : $"Used by {c.UsedBy.Count} workflow{(c.UsedBy.Count == 1 ? "" : "s")}";
        var facts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0), Children = { Ui.Text(used, "muted", "small") } };
        if (c.UsedBy.Count > 0)
        {
            ToolTip.SetTip(facts, string.Join(", ", c.UsedBy));
        }

        if (c.UpdatedAt is { } updated)
        {
            facts.Children.Add(Ui.Text($"Updated {RunFormat.When(updated)}", "muted", "small"));
        }

        var chip = Ui.Chip(TypeIcon(c.Type), trigger: false, 32, 16);
        chip.Margin = new Thickness(0, 0, 12, 0);
        chip.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(chip, Dock.Left);
        DockPanel.SetDock(facts, Dock.Right);

        var row = new DockPanel { Children = { chip } };
        if (editable)
        {
            var delete = new Button { Classes = { "icon", "danger" }, Content = new IconView { Icon = "trash-2", Size = 15 }, VerticalAlignment = VerticalAlignment.Center };
            ToolTip.SetTip(delete, "Delete");
            delete.Click += async (_, _) => await DeleteAsync(c);
            DockPanel.SetDock(delete, Dock.Right);
            row.Children.Add(delete);
        }

        row.Children.Add(facts);
        row.Children.Add(main);

        var card = new Border { Classes = { "card" }, Padding = new Thickness(14, 12), Child = row };
        if (c.Id == _editingId)
        {
            card.Classes.Add("current");
        }

        if (!editable)
        {
            return card;
        }

        var button = new Button { Classes = { "row" }, Padding = default, Content = card, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        ToolTip.SetTip(button, "Edit");
        button.Click += (_, _) => Edit(c);
        return button;
    }

    private async Task DeleteAsync(CredentialSummary c)
    {
        var warning = c.UsedBy.Count > 0
            ? $"\n\nIt's used by: {string.Join(", ", c.UsedBy)}. Those nodes will fail until you pick another credential."
            : "";
        if (TopLevel.GetTopLevel(this) is not Window owner
            || !await Dialogs.ConfirmAsync(owner, "Delete credential", $"Delete \"{c.Name}\"? Its secrets are destroyed and can't be recovered.{warning}", "Delete", danger: true))
        {
            return;
        }

        try
        {
            await _service.DeleteCredentialAsync(c.Id);
            if (_editingId == c.Id)
            {
                CloseForm();
            }

            ShowMessage($"Deleted {c.Name}.");
            await RefreshAsync();
            Changed?.Invoke();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowMessage(e.Message, error: true);
        }
    }

    private sealed class SecretState
    {
        public string Mode { get; set; } = "keep"; // keep, clear or set
        public TextBox? Box { get; set; }
    }

    private void ShowForm(CredentialSummary? existing, string? initialType)
    {
        if (_types.Count == 0)
        {
            ShowMessage("No installed node uses credentials.", error: true);
            return;
        }

        var type = existing?.Type ?? (_types.Any(t => t.Type == initialType) ? initialType! : _types[0].Type);
        var name = new TextBox { Text = existing?.Name, PlaceholderText = "e.g. Pi cluster" };
        var plain = new Dictionary<string, TextBox>();
        var secrets = new Dictionary<string, SecretState>();
        var fieldsPanel = new StackPanel();
        var error = new ContentControl();

        void BuildFields()
        {
            fieldsPanel.Children.Clear();
            plain.Clear();
            secrets.Clear();
            var descriptor = _types.FirstOrDefault(t => t.Type == type);
            if (descriptor is null)
            {
                return;
            }

            foreach (var field in descriptor.Fields)
            {
                Control editor;
                if (field.Secret)
                {
                    var state = new SecretState();
                    secrets[field.Name] = state;
                    editor = SecretEditor(field, existing?.SecretsSet.Contains(field.Name) == true, state, existing?.Id);
                }
                else
                {
                    var box = new TextBox { Text = existing?.Fields.GetValueOrDefault(field.Name) };
                    plain[field.Name] = box;
                    editor = box;
                }

                var label = field.DisplayName + (field.Required ? " *" : "");
                fieldsPanel.Children.Add(Ui.Field(label, editor, field.Description, field.Secret ? "secret" : null));
            }
        }

        Control typeControl;
        var typeHint = Ui.Hint("");
        void UpdateTypeHint()
        {
            var description = _types.FirstOrDefault(t => t.Type == type)?.Description;
            typeHint.Text = description;
            typeHint.IsVisible = !string.IsNullOrEmpty(description);
        }

        if (existing is null)
        {
            var combo = new ComboBox
            {
                ItemsSource = _types.Select(t => t.DisplayName).ToList(),
                SelectedIndex = _types.ToList().FindIndex(t => t.Type == type),
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedIndex >= 0)
                {
                    type = _types[combo.SelectedIndex].Type;
                    BuildFields();
                    UpdateTypeHint();
                }
            };
            typeControl = combo;
        }
        else
        {
            typeControl = Ui.Text(TypeName(type), "strong");
        }

        UpdateTypeHint();
        BuildFields();

        var save = new Button { Classes = { "primary" }, Content = existing is null ? "Create credential" : "Save changes" };
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) => CloseForm();
        save.Click += async (_, _) =>
        {
            var fields = new Dictionary<string, string?>();
            foreach (var (field, box) in plain)
            {
                fields[field] = string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim();
            }

            foreach (var (field, state) in secrets)
            {
                if (state.Mode == "set" && !string.IsNullOrEmpty(state.Box?.Text))
                {
                    fields[field] = state.Box.Text;
                }
                else if (state.Mode == "clear")
                {
                    fields[field] = "";
                }
            }

            var request = new SaveCredentialRequest(name.Text?.Trim() ?? "", type, fields);
            save.IsEnabled = false;
            try
            {
                if (existing is null)
                {
                    var created = await _service.CreateCredentialAsync(request);
                    CloseForm();
                    ShowMessage($"Created {created.Name}. Pick it in a node's Credentials section.");
                    await RefreshAsync();
                    Changed?.Invoke();
                    Created?.Invoke(created);
                }
                else
                {
                    var updated = await _service.UpdateCredentialAsync(existing.Id, request);
                    CloseForm();
                    ShowMessage(updated is null ? "That credential doesn't exist any more." : $"Saved {updated.Name}.", error: updated is null);
                    await RefreshAsync();
                    Changed?.Invoke();
                }
            }
            catch (CredentialValidationException e)
            {
                error.Content = new Border { Classes = { "run-error" }, Child = Ui.Text(e.Message) };
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                error.Content = new Border { Classes = { "run-error" }, Child = Ui.Text(e.Message) };
            }
            finally
            {
                save.IsEnabled = true;
            }
        };

        _formHost.Child = new Border
        {
            Classes = { "card" },
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = existing is null ? "New credential" : $"Edit {existing.Name}", Classes = { "h2" }, Margin = new Thickness(0, 0, 0, 14) },
                    Ui.Field("Type", new StackPanel { Children = { typeControl, typeHint } }),
                    Ui.Field("Name *", name),
                    fieldsPanel,
                    error,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0), Children = { cancel, save } },
                },
            },
        };
        _formHost.IsVisible = true;
        ShowMessage(null);
        name.Focus();
    }

    /// <summary>
    /// A secret field: "Saved and encrypted" with Show, Replace and Clear when it has a saved value, otherwise a masked input
    /// with a show/hide toggle (and, for keys, "Load from file…" and a check of what was pasted).
    /// </summary>
    private Control SecretEditor(CredentialFieldDescriptor field, bool saved, SecretState state, string? credentialId)
    {
        var host = new ContentControl();
        string? shown = null;

        void ShowSaved()
        {
            var replace = new Button { Classes = { "link" }, Content = "Replace" };
            replace.Click += (_, _) => ShowInput();
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { replace } };
            if (state.Mode == "clear")
            {
                line.Children.Insert(0, Ui.Text("Will be cleared when you save.", "muted"));
                var keep = new Button { Classes = { "link" }, Content = "Keep" };
                keep.Click += (_, _) =>
                {
                    state.Mode = "keep";
                    ShowSaved();
                };
                line.Children.Add(keep);
            }
            else
            {
                line.Children.Insert(0, new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children = { new IconView { Icon = "shield-check", Size = 14, Classes = { "ok" }, VerticalAlignment = VerticalAlignment.Center }, Ui.Text("Saved and encrypted") },
                });
                if (!field.Required)
                {
                    var clear = new Button { Classes = { "link", "danger-link" }, Content = "Clear" };
                    clear.Click += (_, _) =>
                    {
                        state.Mode = "clear";
                        ShowSaved();
                    };
                    line.Children.Add(clear);
                }
            }

            if (credentialId is not null)
            {
                var show = new Button { Classes = { "link" }, Content = shown is null ? "Show" : "Hide" };
                show.Click += async (_, _) =>
                {
                    if (shown is not null)
                    {
                        shown = null;
                        ShowSaved();
                        return;
                    }

                    try
                    {
                        var values = await _service.RevealCredentialSecretsAsync(credentialId);
                        if (values is null || !values.TryGetValue(field.Name, out shown))
                        {
                            ShowMessage("No value is saved for this field any more.", error: true);
                        }
                    }
                    catch (Exception e) when (e is NodeExecutionException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                    {
                        ShowMessage(e.Message, error: true);
                    }

                    ShowSaved();
                };
                line.Children.Insert(1, show);
            }

            var savedLine = new Border { Classes = { "connected" }, Child = line };
            if (shown is null)
            {
                host.Content = savedLine;
                return;
            }

            // The saved value, to read or copy: changing it is what Replace is for.
            var value = new TextBox
            {
                Text = shown,
                IsReadOnly = true,
                AcceptsReturn = field.Multiline,
                MaxHeight = 260,
                Margin = new Thickness(0, 6, 0, 0),
            };
            if (field.Multiline)
            {
                value.Classes.Add("mono");
            }

            host.Content = new StackPanel { Children = { savedLine, value } };
        }

        void ShowInput()
        {
            state.Mode = "set";
            var box = new TextBox
            {
                PasswordChar = '•',
                AcceptsReturn = field.Multiline,
                TextWrapping = field.Multiline ? TextWrapping.NoWrap : TextWrapping.NoWrap,
                MinHeight = field.Multiline ? 120 : 0,
                MaxHeight = 260,
                PlaceholderText = field.Multiline && IsKeyField(field) ? "-----BEGIN OPENSSH PRIVATE KEY-----\n…\n-----END OPENSSH PRIVATE KEY-----" : null,
            };
            if (field.Multiline)
            {
                box.Classes.Add("mono");
            }

            state.Box = box;
            var warning = new TextBlock { Classes = { "hint", "warn" }, IsVisible = false };
            box.TextChanged += (_, _) =>
            {
                var problem = KeyProblem(field, box.Text ?? "");
                warning.Text = problem;
                warning.IsVisible = problem is not null;
            };

            var reveal = new Button { Classes = { "icon" }, Content = new IconView { Icon = "eye", Size = 14 } };
            ToolTip.SetTip(reveal, "Show");
            reveal.Click += (_, _) =>
            {
                var hidden = box.PasswordChar != default;
                box.PasswordChar = hidden ? default : '•';
                reveal.Content = new IconView { Icon = hidden ? "eye-off" : "eye", Size = 14 };
                ToolTip.SetTip(reveal, hidden ? "Hide" : "Show");
            };

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 6, 0, 0), Children = { reveal } };
            if (field.Multiline)
            {
                var load = new Button { Content = Icons.Label("file-up", "Load from file…", 14) };
                load.Click += async (_, _) =>
                {
                    if (await PickTextFileAsync() is { } text)
                    {
                        box.Text = text;
                    }
                };
                actions.Children.Add(load);
            }

            if (saved)
            {
                var cancel = new Button { Classes = { "link" }, Content = "Cancel", VerticalAlignment = VerticalAlignment.Center };
                cancel.Click += (_, _) =>
                {
                    state.Mode = "keep";
                    state.Box = null;
                    ShowSaved();
                };
                actions.Children.Add(cancel);
            }

            host.Content = new StackPanel { Children = { box, actions, warning } };
        }

        if (saved)
        {
            ShowSaved();
        }
        else
        {
            ShowInput();
        }

        return host;
    }

    private async Task<string?> PickTextFileAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
        {
            return null;
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Choose a key file", AllowMultiple = false });
        if (files.Count == 0)
        {
            return null;
        }

        await using var stream = await files[0].OpenReadAsync();
        if (stream.CanSeek && stream.Length > 64 * 1024)
        {
            ShowMessage("That file is too large to be a key.", error: true);
            return null;
        }

        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    private static bool IsKeyField(CredentialFieldDescriptor field) => field.Name.Contains("key", StringComparison.OrdinalIgnoreCase);

    /// <summary>Common private-key mistakes: a public key, or text that isn't a key at all.</summary>
    private static string? KeyProblem(CredentialFieldDescriptor field, string value)
    {
        if (!field.Multiline || !IsKeyField(field) || string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim();
        if (PublicKey().IsMatch(text) || text.Contains("PUBLIC KEY", StringComparison.Ordinal))
        {
            return "That's a public key. Paste the private key: the same file without .pub.";
        }

        if (!PrivateKeyHeader().IsMatch(text))
        {
            return "This doesn't look like a private key. Expected text starting with -----BEGIN … PRIVATE KEY-----.";
        }

        return text.Contains("ENCRYPTED", StringComparison.Ordinal) ? "This key is encrypted: fill in its passphrase too." : null;
    }

    [GeneratedRegex(@"^(ssh-(ed25519|rsa|dss)|ecdsa-sha2-)\s")]
    private static partial Regex PublicKey();

    [GeneratedRegex("-----BEGIN [A-Z ]*PRIVATE KEY-----")]
    private static partial Regex PrivateKeyHeader();
}

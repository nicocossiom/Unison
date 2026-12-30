using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Unison.Client;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>
/// An option of a configuration, shown as a control of its type, that reads and writes its value in the JSON object it
/// belongs to. A value equal to its default is left out, so the file holds only what was chosen.
/// </summary>
public abstract partial class SettingField(SchemaNode schema, string key, JsonObject owner, SettingsForm form) : ObservableObject
{
    /// <summary>Its key in the file.</summary>
    public string Key { get; } = key;

    /// <summary>What it may hold.</summary>
    public SchemaNode Schema { get; } = schema;

    /// <summary>The object it is in.</summary>
    protected JsonObject Owner { get; } = owner;

    /// <summary>The form it is in.</summary>
    protected SettingsForm Form { get; } = form;

    /// <summary>Its name.</summary>
    public string Title => Schema.Title;

    /// <summary>What it is for.</summary>
    public string Description => Schema.Description;

    /// <summary>Whether it applies after a restart.</summary>
    public bool Restart => Schema.Restart;

    /// <summary>A name inside a sentence: its first letter small, unless it starts an abbreviation (SSH).</summary>
    internal static string Lower(string title) =>
        title.Length > 1 && char.IsUpper(title[1]) ? title
        : title.Length > 0 ? char.ToLowerInvariant(title[0]) + title[1..]
        : title;

    /// <summary>Whether the search leaves it shown.</summary>
    [ObservableProperty]
    public partial bool Shown { get; set; } = true;

    /// <summary>Its default, as JSON; null when it has none.</summary>
    protected JsonNode? Default => Schema.DefaultFor(Form.Local);

    /// <summary>Whether it matches what is searched: its name, description or key.</summary>
    public virtual bool Matches(string search) =>
        search.Length == 0
        || Title.Contains(search, StringComparison.OrdinalIgnoreCase)
        || Description.Contains(search, StringComparison.OrdinalIgnoreCase)
        || Key.Contains(search, StringComparison.OrdinalIgnoreCase);

    /// <summary>Writes a value: left out when it is the default or empty, unless the option is required.</summary>
    protected void Write(JsonNode? value, bool empty)
    {
        bool required = Form.IsRequired(Owner, Key);
        if (!required && (empty || (Default is not null && value is not null && JsonNode.DeepEquals(value, Default))))
            Owner.Remove(Key);
        else
            Owner[Key] = value;
        Form.Edited(this);
    }

    /// <summary>The field for an option, by its type.</summary>
    public static SettingField For(SchemaNode schema, string key, JsonObject owner, SettingsForm form) =>
        schema switch
        {
            { Type: "boolean" } => new SwitchSetting(schema, key, owner, form),
            { Type: "integer" or "number" } => new NumberSetting(schema, key, owner, form),
            { Type: "string", Enum.Count: > 0 } => new ChoiceSetting(schema, key, owner, form),
            { Type: "array", Items.Type: "object" } => new ItemsSetting(schema, key, owner, form),
            { Type: "array" } => new ListSetting(schema, key, owner, form),
            _ => new TextSetting(schema, key, owner, form),
        };
}

/// <summary>An option of text.</summary>
public sealed partial class TextSetting : SettingField
{
    private readonly bool _loading;

    /// <summary>Makes it.</summary>
    public TextSetting(SchemaNode schema, string key, JsonObject owner, SettingsForm form)
        : base(schema, key, owner, form)
    {
        _loading = true;
        Value = (string?)owner[key] ?? "";
        _loading = false;
    }

    /// <summary>Its value.</summary>
    [ObservableProperty]
    public partial string Value { get; set; }

    /// <summary>What it is when empty.</summary>
    public string Placeholder =>
        Schema.IsPath ? UiText.APathOnTheServerSComputer
        : Default is { } value ? $"{value}"
        : "";

    partial void OnValueChanged(string value)
    {
        if (!_loading)
            Write(JsonValue.Create(value), value.Length == 0);
    }
}

/// <summary>An option of a number.</summary>
public sealed partial class NumberSetting : SettingField
{
    private readonly bool _loading;

    /// <summary>Makes it.</summary>
    public NumberSetting(SchemaNode schema, string key, JsonObject owner, SettingsForm form)
        : base(schema, key, owner, form)
    {
        _loading = true;
        Value = (decimal?)owner[key] ?? (decimal?)Default;
        _loading = false;
    }

    /// <summary>Its value.</summary>
    [ObservableProperty]
    public partial decimal? Value { get; set; }

    /// <summary>The least it may be.</summary>
    public decimal Minimum => Schema.Minimum ?? decimal.MinValue;

    /// <summary>The most it may be.</summary>
    public decimal Maximum => Schema.Maximum ?? decimal.MaxValue;

    partial void OnValueChanged(decimal? value)
    {
        if (!_loading)
            Write(value is { } number ? JsonValue.Create(number) : null, value is null);
    }
}

/// <summary>An option that is on or off.</summary>
public sealed partial class SwitchSetting : SettingField
{
    private readonly bool _loading;

    /// <summary>Makes it.</summary>
    public SwitchSetting(SchemaNode schema, string key, JsonObject owner, SettingsForm form)
        : base(schema, key, owner, form)
    {
        _loading = true;
        Value = (bool?)owner[key] ?? (bool?)Default ?? false;
        _loading = false;
    }

    /// <summary>Its value.</summary>
    [ObservableProperty]
    public partial bool Value { get; set; }

    /// <summary>What turning it this way weakens, while it is that way; null otherwise.</summary>
    public string? Warning => Schema.Warning is { } warning && (bool?)Schema.WarnWhen == Value ? warning : null;

    partial void OnValueChanged(bool value)
    {
        OnPropertyChanged(nameof(Warning));
        if (!_loading)
            Write(JsonValue.Create(value), false);
    }
}

/// <summary>An option of one of a few values.</summary>
public sealed partial class ChoiceSetting : SettingField
{
    private readonly bool _loading;

    /// <summary>Makes it.</summary>
    public ChoiceSetting(SchemaNode schema, string key, JsonObject owner, SettingsForm form)
        : base(schema, key, owner, form)
    {
        _loading = true;
        Value = (string?)owner[key] ?? (string?)Default ?? schema.Enum[0];
        _loading = false;
    }

    /// <summary>The values it may take.</summary>
    public IReadOnlyList<string> Choices => Schema.Enum;

    /// <summary>Its value.</summary>
    [ObservableProperty]
    public partial string Value { get; set; }

    partial void OnValueChanged(string value)
    {
        if (!_loading)
            Write(JsonValue.Create(value), false);
    }
}

/// <summary>A piece of text in a list option.</summary>
public sealed partial class ListEntry(ListSetting list, string value) : ObservableObject
{
    /// <summary>Its text.</summary>
    [ObservableProperty]
    public partial string Value { get; set; } = value;

    /// <summary>What it is, as a placeholder.</summary>
    public string Placeholder => list.Schema.Items?.Title ?? "";

    partial void OnValueChanged(string value) => list.Save();

    /// <summary>Takes it out of the list.</summary>
    [RelayCommand]
    public void Remove() => list.Remove(this);
}

/// <summary>An option that is a list of text: computers, arguments.</summary>
public sealed partial class ListSetting : SettingField
{
    /// <summary>Makes it.</summary>
    public ListSetting(SchemaNode schema, string key, JsonObject owner, SettingsForm form)
        : base(schema, key, owner, form)
    {
        foreach (JsonNode? each in owner[key] as JsonArray ?? [])
            Entries.Add(new ListEntry(this, (string?)each ?? ""));
    }

    /// <summary>Its entries.</summary>
    public ObservableCollection<ListEntry> Entries { get; } = [];

    /// <summary>What adding one adds.</summary>
    public string AddText => $"Add {Lower(Schema.Items?.Title ?? "one")}";

    /// <inheritdoc/>
    public override bool Matches(string search) =>
        base.Matches(search) || Entries.Any(each => each.Value.Contains(search, StringComparison.OrdinalIgnoreCase));

    /// <summary>Adds an empty entry.</summary>
    [RelayCommand]
    public void Add()
    {
        Entries.Add(new ListEntry(this, ""));
        Save();
    }

    internal void Remove(ListEntry entry)
    {
        Entries.Remove(entry);
        Save();
    }

    internal void Save()
    {
        JsonArray list = [.. Entries.Select(each => (JsonNode?)JsonValue.Create(each.Value))];
        Write(list, list.Count == 0);
    }
}

/// <summary>One object of a list option: a pool, an app.</summary>
public sealed partial class SettingItem : ObservableObject
{
    private readonly ItemsSetting _list;

    /// <summary>Makes it, with a field for each of its options.</summary>
    public SettingItem(ItemsSetting list, JsonObject value, SettingsForm form)
    {
        _list = list;
        Value = value;
        foreach ((string key, SchemaNode option) in list.Schema.Items!.Properties.Where(each => !each.Schema.Hidden))
            Fields.Add(SettingField.For(option, key, value, form));
    }

    /// <summary>Its JSON.</summary>
    public JsonObject Value { get; }

    /// <summary>Its options.</summary>
    public ObservableCollection<SettingField> Fields { get; } = [];

    /// <summary>Its name, or what it is when it has none yet.</summary>
    public string Header => (string?)Value["name"] is { Length: > 0 } name ? name : $"New {SettingField.Lower(_list.Schema.Items!.Title)}";

    /// <summary>Whether its options are shown.</summary>
    [ObservableProperty]
    public partial bool Open { get; set; }

    /// <summary>Whether removing it waits for a second press.</summary>
    [ObservableProperty]
    public partial bool ConfirmingRemove { get; set; }

    internal void Named() => OnPropertyChanged(nameof(Header));

    /// <summary>Takes it out of the list, after a second press.</summary>
    [RelayCommand]
    public void Remove()
    {
        if (!ConfirmingRemove)
        {
            ConfirmingRemove = true;
            return;
        }
        _list.Remove(this);
    }

    /// <summary>Shows or hides its options.</summary>
    [RelayCommand]
    public void Toggle() => Open = !Open;
}

/// <summary>An option that is a list of objects: pools, apps.</summary>
public sealed partial class ItemsSetting : SettingField
{
    /// <summary>Makes it.</summary>
    public ItemsSetting(SchemaNode schema, string key, JsonObject owner, SettingsForm form)
        : base(schema, key, owner, form)
    {
        if (owner[key] is JsonArray list)
            foreach (JsonObject each in list.OfType<JsonObject>())
                Items.Add(new SettingItem(this, each, form));
    }

    /// <summary>Its objects.</summary>
    public ObservableCollection<SettingItem> Items { get; } = [];

    /// <summary>What adding one adds.</summary>
    public string AddText => (UiText.Spanish ? $"Añadir {Lower(Schema.Items!.Title)}" : $"Add {Lower(Schema.Items!.Title)}");

    /// <inheritdoc/>
    public override bool Matches(string search) =>
        base.Matches(search)
        || Items.Any(item =>
            item.Header.Contains(search, StringComparison.OrdinalIgnoreCase) || item.Fields.Any(field => field.Matches(search))
        );

    /// <summary>Adds an object with what it needs, open to fill in.</summary>
    [RelayCommand]
    public void Add()
    {
        JsonObject made = (JsonObject)Schema.Items!.New(Form.Local);
        Items.Add(new SettingItem(this, made, Form) { Open = true });
        Save();
    }

    internal void Remove(SettingItem item)
    {
        Items.Remove(item);
        Save();
    }

    internal void Save()
    {
        // The objects are written as they stand; each is its own JSON object, so it is copied into the list.
        JsonArray list = [.. Items.Select(item => item.Value.DeepClone())];
        Write(list, list.Count == 0);
        foreach (SettingItem item in Items)
            item.Named();
    }
}

/// <summary>A group of options, as the forms show them.</summary>
public sealed partial class SettingGroup(string name) : ObservableObject
{
    /// <summary>Its name.</summary>
    public string Name { get; } = name;

    /// <summary>Its options.</summary>
    public ObservableCollection<SettingField> Fields { get; } = [];

    /// <summary>Whether any of its options is shown.</summary>
    [ObservableProperty]
    public partial bool Shown { get; set; } = true;
}

/// <summary>
/// The server's configuration as forms, by group and searchable, or as JSON text, with completion and checks from the
/// schema the server gives. Both edit the same configuration; it is saved as a whole.
/// </summary>
public sealed partial class SettingsForm(MainViewModel main) : ObservableObject
{
    private string _saved = "";
    private JsonObject _model = [];
    private bool _writingText;

    /// <summary>The schema, once read.</summary>
    [ObservableProperty]
    public partial SchemaNode? Schema { get; private set; }

    /// <summary>Whether the server is a local one, whose shared-only options are left out.</summary>
    public bool Local => main.Info?.Local == true;

    /// <summary>The groups of options.</summary>
    public ObservableCollection<SettingGroup> Groups { get; } = [];

    /// <summary>What is searched for.</summary>
    [ObservableProperty]
    public partial string Search { get; set; } = "";

    /// <summary>Whether nothing matches what is searched for.</summary>
    [ObservableProperty]
    public partial bool NothingFound { get; private set; }

    /// <summary>Whether it shows the JSON text rather than the forms.</summary>
    [ObservableProperty]
    public partial bool AsText { get; set; }

    /// <summary>The configuration as JSON text.</summary>
    [ObservableProperty]
    public partial string Text { get; set; } = "";

    /// <summary>What is wrong with the text.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<JsonProblem> Problems { get; private set; } = [];

    /// <summary>Whether something differs from what the server has.</summary>
    [ObservableProperty]
    public partial bool Changed { get; private set; }

    /// <summary>What saving would weaken, waiting for the person to confirm; empty when nothing.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<string> Warnings { get; private set; } = [];

    /// <summary>Whether a save waits for the warnings to be confirmed.</summary>
    public bool Confirming => Warnings.Count > 0;

    /// <summary>Whether the text is right, so it may be saved or shown as forms.</summary>
    public bool TextRight => Problems.Count == 0;

    partial void OnWarningsChanged(IReadOnlyList<string> value) => OnPropertyChanged(nameof(Confirming));

    partial void OnProblemsChanged(IReadOnlyList<JsonProblem> value) => OnPropertyChanged(nameof(TextRight));

    partial void OnSearchChanged(string value) => Filter();

    partial void OnAsTextChanged(bool value)
    {
        if (value)
            WriteText();
        else if (!TextRight)
        {
            // Forms show only a configuration that is right: the text stays until it is.
            AsText = true;
            main.Say(UiText.FixTheConfigurationFirst + Problems[0], true);
        }
        else
            Build();
    }

    partial void OnTextChanged(string value)
    {
        if (_writingText || Schema is null)
            return;
        Problems = JsonText.Check(value, Schema, Local, out JsonObject? parsed);
        if (parsed is not null && Problems.Count == 0)
            _model = parsed;
        Changed = !SameAsSaved(value);
        Warnings = [];
    }

    /// <summary>Reads the configuration and its schema from the server, dropping changes not saved.</summary>
    /// <param name="client">Authenticated client for the selected server.</param>
    /// <returns>A task representing retrieval of the editable server settings.</returns>
    public async Task LoadAsync(ServerClient client)
    {
        Schema ??= SchemaNode.Parse(await client.Server.ConfigSchemaAsync());
        _saved = await client.Server.ConfigAsync();
        _model = JsonNode.Parse(_saved) as JsonObject ?? [];
        Changed = false;
        Warnings = [];
        Problems = [];
        Build();
        if (AsText)
            WriteText();
    }

    /// <summary>Reads it again, dropping changes not saved.</summary>
    /// <returns>A task that completes after reloading the saved settings.</returns>
    [RelayCommand]
    public Task DiscardAsync() => main.TryAsync(LoadAsync);

    /// <summary>Saves the configuration; what weakens security is confirmed first.</summary>
    /// <returns>A task that completes after validation and any save attempt.</returns>
    [RelayCommand]
    public async Task SaveAsync()
    {
        if (!TextRight)
        {
            main.Say(UiText.FixTheConfigurationFirst + Problems[0], true);
            return;
        }
        List<string> warnings = WarningsAgainstSaved();
        if (warnings.Count > 0 && !Confirming)
        {
            Warnings = warnings;
            return;
        }
        await SaveNowAsync();
    }

    /// <summary>Keeps what weakens security as the server has it, dropping that change.</summary>
    [RelayCommand]
    public void KeepSafe()
    {
        JsonObject saved = JsonNode.Parse(_saved) as JsonObject ?? [];
        foreach ((string key, SchemaNode option) in Schema?.Properties ?? [])
            if (option.Warning is not null)
            {
                if (saved[key] is { } value)
                    _model[key] = value.DeepClone();
                else
                    _model.Remove(key);
            }
        Warnings = [];
        Build();
        if (AsText)
            WriteText();
        Changed = !SameAsSaved(Json());
    }

    /// <summary>Saves, the warnings read.</summary>
    /// <returns>A task that completes after applying the confirmed settings.</returns>
    [RelayCommand]
    public Task ConfirmSaveAsync() => SaveNowAsync();

    private async Task SaveNowAsync()
    {
        string json = Json();
        bool restart = RestartOptionsChanged(json);
        if (await main.TryAsync(client => client.Server.SetConfigAsync(json)))
        {
            _saved = json;
            Changed = false;
            Warnings = [];
            main.Say(restart ? UiText.SavedThePortAddressAndCertificateApply : "Saved.");
            await main.ReconnectAsync();
        }
    }

    /// <summary>Whether an option is required in the object it is in.</summary>
    internal bool IsRequired(JsonObject owner, string key) =>
        owner == _model ? Schema?.Required.Contains(key) == true : Schema is not null && RequiredIn(owner, key);

    private bool RequiredIn(JsonObject owner, string key) =>
        Schema!.Properties.Any(each =>
            each.Schema.Items is { Type: "object" } items && items.Required.Contains(key) && items.Property(key) is not null
        );

    /// <summary>A field changed its value.</summary>
    internal void Edited(SettingField field)
    {
        // Objects of a list are copies: the list writes them again.
        foreach (ItemsSetting list in Groups.SelectMany(group => group.Fields).OfType<ItemsSetting>())
            if (list.Items.Any(item => item.Fields.Contains(field)))
                list.Save();
        Changed = !SameAsSaved(Json());
        Warnings = [];
    }

    private void Build()
    {
        Groups.Clear();
        if (Schema is null)
            return;
        foreach ((string key, SchemaNode option) in Schema.Properties)
        {
            if (option.Hidden || (Local && option.Shared))
                continue;
            string category = option.Category ?? "Other";
            SettingGroup group = Groups.FirstOrDefault(each => each.Name == category) ?? Add(new SettingGroup(category));
            group.Fields.Add(SettingField.For(option, key, _model, this));
        }
        Filter();

        SettingGroup Add(SettingGroup group)
        {
            Groups.Add(group);
            return group;
        }
    }

    private void Filter()
    {
        string search = Search.Trim();
        foreach (SettingGroup group in Groups)
        {
            bool groupMatches = search.Length > 0 && group.Name.Contains(search, StringComparison.OrdinalIgnoreCase);
            foreach (SettingField field in group.Fields)
                field.Shown = groupMatches || field.Matches(search);
            group.Shown = group.Fields.Any(field => field.Shown);
        }
        NothingFound = Groups.Count > 0 && !Groups.Any(group => group.Shown);
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    // One kind of line break on every system, as the editor types it.
    private string Json() => _model.ToJsonString(Indented).Replace("\r\n", "\n", StringComparison.Ordinal);

    private void WriteText()
    {
        _writingText = true;
        Text = Json();
        _writingText = false;
        Problems = [];
    }

    private bool SameAsSaved(string json)
    {
        try
        {
            return JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(_saved));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private List<string> WarningsAgainstSaved()
    {
        JsonObject saved = JsonNode.Parse(_saved) as JsonObject ?? [];
        List<string> warnings = [];
        foreach ((string key, SchemaNode option) in Schema?.Properties ?? [])
        {
            if (option.Warning is not { } warning || option.WarnWhen is not { } risky || (Local && option.Shared))
                continue;
            JsonNode? now = _model[key] ?? option.DefaultFor(Local);
            JsonNode? before = saved[key] ?? option.DefaultFor(Local);
            if (JsonNode.DeepEquals(now, risky) && !JsonNode.DeepEquals(before, risky))
                warnings.Add($"{option.Title}: {warning}");
        }
        return warnings;
    }

    private bool RestartOptionsChanged(string json)
    {
        JsonObject saved = JsonNode.Parse(_saved) as JsonObject ?? [];
        JsonObject now = JsonNode.Parse(json) as JsonObject ?? [];
        return Schema?.Properties.Any(each => each.Schema.Restart && !JsonNode.DeepEquals(saved[each.Key], now[each.Key])) == true;
    }
}

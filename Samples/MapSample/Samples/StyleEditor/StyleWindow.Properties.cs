using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace MapSample.Samples.StyleEditor;

public sealed partial class StyleWindow
{
    private JsonObject _draft = new();
    private readonly Dictionary<TreeViewNode, JsonObject> _layers = [];

    private void LoadDesigner(JsonObject style)
    {
        string? previous = LayerTree.SelectedNode?.Content as string;
        _draft = style;
        _layers.Clear();
        LayerTree.RootNodes.Clear();
        TreeViewNode? selected = null;
        foreach (var group in _draft["layers"]!.AsArray().OfType<JsonObject>()
            .GroupBy(layer => layer["type"]!.GetValue<string>()))
        {
            string title = group.Key switch
            {
                "fill" => "Areas",
                "fill-extrusion" => "3D areas",
                "line" => "Lines",
                "circle" => "Points",
                "symbol" => "Labels and symbols",
                "background" => "Background",
                _ => group.Key,
            };
            var parent = new TreeViewNode { Content = $"{title} ({group.Count()})" };
            foreach (var layer in group)
            {
                string id = layer["id"]!.GetValue<string>();
                var node = new TreeViewNode { Content = id };
                parent.Children.Add(node);
                _layers.Add(node, layer);
                if (selected is null || id == previous)
                    selected = node;
            }
            parent.IsExpanded = selected?.Parent == parent;
            LayerTree.RootNodes.Add(parent);
        }
        LayerTree.SelectedNode = selected;
        ShowProperties();
    }

    private void LayerTree_SelectionChanged(TreeView sender, TreeViewSelectionChangedEventArgs args) =>
        ShowProperties();

    private void Changed()
    {
        StyleStatus.Text = "Unapplied changes. Apply to preview.";
    }

    private void ShowProperties()
    {
        PropertiesPanel.Children.Clear();
        ExpressionMenu.Items.Clear();
        Expressions.IsEnabled = false;
        PropertyScroll.ChangeView(null, 0, null, true);
        if (LayerTree.SelectedNode is not { } node || !_layers.TryGetValue(node, out var layer))
        {
            PropertyTitle.Text = _layers.Count == 0 ? "No layers in this style" : "Expand a group and select a layer";
            return;
        }
        string type = layer["type"]!.GetValue<string>();
        PropertyTitle.Text = $"{node.Content}  ·  {type}";
        ToolTipService.SetToolTip(PropertyTitle, PropertyTitle.Text);
        var visible = new ToggleSwitch
        {
            IsOn = layer["layout"]?["visibility"]?.ToString() != "none",
            OnContent = "Visible",
            OffContent = "Hidden",
        };
        visible.Toggled += (_, _) =>
        {
            layer["layout"] ??= new JsonObject();
            layer["layout"]!["visibility"] = visible.IsOn ? "visible" : "none";
            Changed();
        };
        AddRow("Visibility", "visibility", visible);
        string[] columns = [];
        if (layer["source-layer"] is JsonValue source)
        {
            AddRow("Source layer", "source-layer", new TextBlock { Text = source.GetValue<string>(), TextWrapping = TextWrapping.Wrap });
            columns = _document.Fields(source.GetValue<string>());
        }
        if (type == "symbol" && columns.Length > 0)
            AddLabelField(layer, columns);

        foreach (string section in new[] { "paint", "layout" })
        {
            var fields = layer[section] as JsonObject;
            var defaults = Defaults(type, section);
            if (type != "background")
            {
                foreach (string property in (fields ?? new JsonObject()).Select(p => p.Key)
                    .Union(defaults.Select(p => p.Key)).Where(k => k != "visibility" && k.Length > 0))
                {
                    var item = new MenuFlyoutItem { Text = property };
                    item.Click += async (_, _) => await EditExpressionAsync(layer, section, property, defaults[property]);
                    ExpressionMenu.Items.Add(item);
                }
            }
            foreach (var (key, value) in fields ?? new JsonObject())
            {
                if (key.Length == 0 || key == "visibility" || value is null ||
                    key == "text-field" && columns.Length > 0)
                    continue;
                if (value is JsonArray get && GetField(get) is string field && columns.Contains(field))
                {
                    AddFieldChoice(key.Replace('-', ' '), key, columns, field, selected => get[1] = selected);
                    continue;
                }
                AddProperty(key, value, updated => fields![key] = updated, section);
            }
            foreach (var (key, value) in defaults)
            {
                if (value is null || fields?.ContainsKey(key) == true)
                    continue;
                AddProperty(key, value, updated =>
                {
                    layer[section] ??= new JsonObject();
                    layer[section]![key] = updated;
                });
            }
        }
        AddProperty("minzoom", layer["minzoom"] ?? JsonValue.Create(0d)!, value => layer["minzoom"] = value);
        AddProperty("maxzoom", layer["maxzoom"] ?? JsonValue.Create(24d)!, value => layer["maxzoom"] = value);
        if (layer["source-layer"] is not null)
        {
            var item = new MenuFlyoutItem { Text = "filter" };
            item.Click += async (_, _) => await EditExpressionAsync(layer, null, "filter", null);
            ExpressionMenu.Items.Add(item);
        }
        Expressions.IsEnabled = ExpressionMenu.Items.Count > 0;
        if (layer["filter"] is JsonArray filter)
        {
            if (filter.Count >= 2 && filter[0] is JsonValue operation &&
                operation.TryGetValue<string>(out var op) && op is "==" or "!=" or "in" or "!in" or "has" or "!has" or "<" or "<=" or ">" or ">=")
            {
                var target = filter[1] is JsonArray lookup && GetField(lookup) is not null ? lookup : filter;
                if (target[1] is JsonValue key && key.TryGetValue<string>(out var name) && columns.Contains(name))
                    AddFieldChoice("Filter field", "filter-field", columns, name, selected => target[1] = selected);
            }
            AddProperty("filter", filter, value => layer["filter"] = value);
        }
    }

    private static string? GetField(JsonArray expression) =>
        expression.Count == 2 && expression[0] is JsonValue op && op.TryGetValue<string>(out var name) &&
        name == "get" && expression[1] is JsonValue key && key.TryGetValue<string>(out var field) ? field : null;

    private void AddFieldChoice(string label, string key, string[] columns, string current, Action<string> set)
    {
        var list = new ComboBox { ItemsSource = columns, SelectedItem = current, HorizontalAlignment = HorizontalAlignment.Stretch };
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedItem is not string field)
                return;
            set(field);
            Changed();
        };
        AddRow(label, key, list);
    }

    private void AddLabelField(JsonObject layer, string[] columns)
    {
        var original = layer["layout"]?["text-field"];
        string? current = original is JsonArray expression ? GetField(expression) : null;
        if (original is JsonValue text && text.TryGetValue<string>(out var token))
            current = columns.FirstOrDefault(column => token == "{" + column + "}");
        int index = Array.IndexOf(columns, current);
        var list = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        list.Items.Add("Custom text");
        foreach (var column in columns)
            list.Items.Add(column);
        list.Items.Add("Expression...");
        int expressionIndex = columns.Length + 1;
        bool isExpression = original is JsonArray && index < 0;
        list.SelectedIndex = isExpression ? expressionIndex : index + 1;
        AddRow("Label field", "LabelField", list);

        string custom = original is JsonValue && index < 0 ? original.ToString() : "";
        void Set(JsonNode? value)
        {
            layer["layout"] ??= new JsonObject();
            layer["layout"]!["text-field"] = value;
            Changed();
        }
        var box = new TextBox { Text = custom, IsSpellCheckEnabled = false };
        box.TextChanged += (_, _) => Set(box.Text);
        var customPanel = PropertyRow("Label text", "text-field", box);
        customPanel.Visibility = list.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        PropertiesPanel.Children.Add(customPanel);
        var edit = new Button { Content = "Edit expression...", Visibility = isExpression ? Visibility.Visible : Visibility.Collapsed };
        edit.Click += async (_, _) => await EditExpressionAsync(layer, "layout", "text-field", null);
        AutomationProperties.SetAutomationId(edit, "EditLabelExpression");
        PropertiesPanel.Children.Add(edit);
        list.SelectionChanged += async (_, _) =>
        {
            if (list.SelectedIndex < 0)
                return;
            if (list.SelectedIndex == expressionIndex)
            {
                await EditExpressionAsync(layer, "layout", "text-field", JsonValue.Create(""));
                return;
            }
            edit.Visibility = Visibility.Collapsed;
            customPanel.Visibility = list.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            Set(list.SelectedIndex == 0 ? box.Text : "{" + columns[list.SelectedIndex - 1] + "}");
        };
    }

    private static JsonObject Defaults(string type, string section) => (type, section) switch
    {
        ("background", "paint") => new() { ["background-opacity"] = 1d },
        ("fill", "paint") => new() { ["fill-color"] = "#000000", ["fill-opacity"] = 1d },
        ("fill-extrusion", "paint") => new() { ["fill-extrusion-color"] = "#000000", ["fill-extrusion-opacity"] = 1d, ["fill-extrusion-height"] = 0d },
        ("line", "paint") => new() { ["line-color"] = "#000000", ["line-width"] = 1d, ["line-opacity"] = 1d },
        ("circle", "paint") => new()
        {
            ["circle-color"] = "#000000",
            ["circle-radius"] = 5d,
            ["circle-opacity"] = 1d,
            ["circle-stroke-color"] = "#000000",
            ["circle-stroke-width"] = 0d,
            ["circle-stroke-opacity"] = 1d,
        },
        ("symbol", "paint") => new() { ["text-color"] = "#000000", ["text-opacity"] = 1d, ["text-halo-color"] = "#00000000", ["text-halo-width"] = 0d },
        ("symbol", "layout") => new() { ["text-size"] = 16d },
        _ => new(),
    };

    private void AddProperty(string key, JsonNode value, Action<JsonNode> write, string? section = null)
    {
        string label = key switch
        {
            "minzoom" => "Minimum zoom",
            "maxzoom" => "Maximum zoom",
            _ => char.ToUpperInvariant(key[0]) + key[1..].Replace('-', ' '),
        };
        void Set(JsonNode updated)
        {
            write(updated);
            Changed();
        }
        if (value is JsonValue literal)
        {
            if (literal.TryGetValue<double>(out double number))
            {
                AddRow(label, key, NumberEditor(key, number, n => Set(n)));
                return;
            }
            if (literal.TryGetValue<bool>(out bool flag))
            {
                var toggle = new ToggleSwitch { IsOn = flag };
                toggle.Toggled += (_, _) => Set(toggle.IsOn);
                AddRow(label, key, toggle);
                return;
            }
            if (literal.TryGetValue<string>(out string? text))
            {
                if (key.EndsWith("-color", StringComparison.Ordinal) && StyleDocument.TryColor(text, out var color))
                {
                    AddRow(label, key, ColorEditor(text, color, Set));
                    return;
                }
                string[] choices = key switch
                {
                    "line-cap" => ["butt", "round", "square"],
                    "line-join" => ["bevel", "round", "miter"],
                    "symbol-placement" => ["point", "line"],
                    "text-transform" => ["none", "uppercase", "lowercase"],
                    "text-justify" => ["auto", "left", "center", "right"],
                    "circle-pitch-scale" or "circle-pitch-alignment" or "circle-translate-anchor" or
                        "fill-translate-anchor" => ["map", "viewport"],
                    _ => [],
                };
                if (choices.Contains(text))
                {
                    var list = new ComboBox { ItemsSource = choices, SelectedItem = text, HorizontalAlignment = HorizontalAlignment.Stretch };
                    list.SelectionChanged += (_, _) =>
                    {
                        if (list.SelectedItem is string choice)
                            Set(choice);
                    };
                    AddRow(label, key, list);
                    return;
                }
                var box = new TextBox { Text = text, IsSpellCheckEnabled = false };
                box.TextChanged += (_, _) => Set(box.Text);
                AddRow(label, key, box);
                return;
            }
        }

        if (value is JsonArray array && array.Count > 0 &&
            array.All(item => item is JsonValue v && v.TryGetValue<double>(out _)))
        {
            for (int i = 0; i < array.Count; i++)
            {
                int index = i;
                AddRow($"{label} {i + 1}", $"{key}-{i}", NumberEditor(key, array[i]!.GetValue<double>(), n =>
                {
                    array[index] = n;
                    Changed();
                }));
            }
            return;
        }
        if (key == "text-font" && value is JsonArray fonts &&
            fonts.Count == 1 && fonts[0] is JsonValue font && font.TryGetValue<string>(out string? family))
        {
            var box = new TextBox { Text = family, IsSpellCheckEnabled = false };
            box.TextChanged += (_, _) => Set(new JsonArray(box.Text));
            AddRow(label, key, box);
            return;
        }
        if (value is JsonArray stops && stops.Count >= 7 && stops.Count % 2 == 1 &&
            stops[0]?.ToJsonString() == "\"interpolate\"" && stops[2]?.ToJsonString() == "[\"zoom\"]" &&
            stops.Skip(3).All(item => item is JsonValue v && v.TryGetValue<double>(out _)))
        {
            var expander = new Expander
            {
                Header = $"{label} by zoom",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            var rows = new StackPanel { Spacing = 6 };
            for (int i = 3; i < stops.Count; i += 2)
            {
                int index = i + 1;
                var editor = NumberEditor(key, stops[index]!.GetValue<double>(), n =>
                {
                    stops[index] = n;
                    Changed();
                });
                rows.Children.Add(PropertyRow($"Zoom {stops[i]}", $"{key}-{index}", editor));
            }
            expander.Content = rows;
            AutomationProperties.SetAutomationId(expander, key);
            PropertiesPanel.Children.Add(expander);
            return;
        }
        var edit = new Button { Content = key == "filter" ? "Edit filter..." : "Edit expression..." };
        edit.Click += async (_, _) => await EditExpressionAsync(_layers[LayerTree.SelectedNode], section, key, value);
        AddRow(label, key, edit);
    }

    private async Task EditExpressionAsync(JsonObject layer, string? section, string key, JsonNode? fallback)
    {
        var fields = section is null ? layer : layer[section] as JsonObject;
        var value = fields?[key] ?? fallback;
        string[] columns = _document.Fields(layer["source-layer"]?.GetValue<string>());
        var column = new ComboBox { Header = "Field", ItemsSource = columns, HorizontalAlignment = HorizontalAlignment.Stretch };
        if (columns.Length > 0)
            column.SelectedIndex = Math.Max(0, Array.IndexOf(columns, "name"));
        var panel = new StackPanel { Spacing = 8 };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var input = new TextBox
        {
            Text = value?.ToJsonString() ?? "",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 100,
            MaxHeight = 320,
            IsSpellCheckEnabled = false,
            Header = "Expression or value (JSON)",
        };
        AutomationProperties.SetAutomationId(input, "ExpressionInput");
        AutomationProperties.SetAutomationId(column, "ExpressionField");
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        JsonArray Field() => new("get", (string)column.SelectedItem);
        if (columns.Length > 0)
        {
            panel.Children.Add(column);
            var insert = new Button { Content = "Insert field" };
            AutomationProperties.SetAutomationId(insert, "InsertField");
            insert.Click += (_, _) => input.SelectedText = Field().ToJsonString();
            actions.Children.Add(insert);
            var example = new Button { Content = key == "text-field" ? "Combine text" : "Match field" };
            AutomationProperties.SetAutomationId(example, "FieldExample");
            example.Click += (_, _) =>
            {
                var expression = key switch
                {
                    "filter" => new JsonArray("==", Field(), "value"),
                    "text-field" => new JsonArray("concat", "Label: ", Field()),
                    _ => new JsonArray("match", Field(), "value", key.EndsWith("-color") ? JsonValue.Create("#ff6600") :
                        value is JsonValue scalar && scalar.TryGetValue<double>(out double d) ? JsonValue.Create(d / 2) : value?.DeepClone(), value?.DeepClone()),
                };
                input.Text = expression.ToJsonString();
            };
            actions.Children.Add(example);
            if (value is null && key == "filter")
                input.Text = new JsonArray("==", Field(), "value").ToJsonString();
        }
        if (value is JsonValue number && number.TryGetValue<double>(out double n))
        {
            var zoom = new Button { Content = "By zoom" };
            zoom.Click += (_, _) => input.Text = new JsonArray("interpolate", new JsonArray("linear"),
                new JsonArray("zoom"), 5, n / 2, 15, n).ToJsonString();
            actions.Children.Add(zoom);
        }
        panel.Children.Add(actions);
        input.SelectAll();
        panel.Children.Add(input);
        panel.Children.Add(error);
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = $"Expression: {key}",
            Content = panel,
            PrimaryButtonText = "Set",
            CloseButtonText = "Cancel",
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            try
            {
                var updated = JsonNode.Parse(input.Text) ?? throw new InvalidDataException("Enter a value.");
                var candidate = _draft.DeepClone().AsObject();
                var target = candidate["layers"]!.AsArray().OfType<JsonObject>()
                    .Single(l => l["id"]!.GetValue<string>() == layer["id"]!.GetValue<string>());
                if (section is not null)
                {
                    target[section] ??= new JsonObject();
                    target = target[section]!.AsObject();
                }
                target[key] = updated;
                _document.Validate(candidate);
                if (section is not null)
                    layer[section] ??= new JsonObject();
                (section is null ? layer : layer[section]!.AsObject())[key] = updated.DeepClone();
                Changed();
            }
            catch (Exception exception) when (IsStyleError(exception))
            {
                args.Cancel = true;
                error.Text = exception.Message;
            }
        };
        await dialog.ShowAsync();
        ShowProperties();
    }

    private static NumberBox NumberEditor(string key, double value, Action<double> set)
    {
        bool opacity = key.EndsWith("-opacity", StringComparison.Ordinal);
        bool zoom = key is "minzoom" or "maxzoom";
        var box = new NumberBox
        {
            Minimum = opacity || zoom || key.EndsWith("-width") || key.EndsWith("-radius") ? 0 : double.MinValue,
            Maximum = opacity ? 1 : zoom ? 24 : double.MaxValue,
            SmallChange = opacity ? 0.05 : zoom ? 1 : 0.5,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            Value = value,
        };
        box.ValueChanged += (_, args) =>
        {
            if (double.IsFinite(args.NewValue))
                set(args.NewValue);
            else
                box.Value = args.OldValue;
        };
        return box;
    }

    private static Button ColorEditor(string text, Windows.UI.Color color, Action<JsonNode> set)
    {
        var swatch = new Border
        {
            Width = 28,
            Height = 18,
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(color),
        };
        var caption = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 170 };
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        content.Children.Add(swatch);
        content.Children.Add(caption);
        var button = new Button { Content = content };
        button.Click += (_, _) =>
        {
            var picker = new ColorPicker { Color = color, IsAlphaEnabled = true };
            var flyout = new Flyout { Content = picker };
            picker.ColorChanged += (_, args) =>
            {
                var c = args.NewColor;
                color = c;
                string hex = $"#{c.R:x2}{c.G:x2}{c.B:x2}" + (c.A == 255 ? "" : $"{c.A:x2}");
                swatch.Background = new SolidColorBrush(c);
                caption.Text = hex;
                set(hex);
            };
            flyout.ShowAt(button);
        };
        return button;
    }

    private void AddRow(string label, string key, FrameworkElement editor) =>
        PropertiesPanel.Children.Add(PropertyRow(label, key, editor));

    private static Grid PropertyRow(string label, string key, FrameworkElement editor)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(145) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
        AutomationProperties.SetAutomationId(editor, key);
        AutomationProperties.SetName(editor, label);
        Grid.SetColumn(editor, 1);
        row.Children.Add(editor);
        return row;
    }
}

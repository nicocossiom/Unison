# Targets

A target names a control. It is names joined by `/`, each found below the one before at any depth:

| Target | Finds |
|---|---|
| `saveButton` | The control named `saveButton` anywhere in the open windows |
| `videoPlayer/qualityCombo` | `qualityCombo` somewhere inside `videoPlayer` |
| `detailsForm/type=Button#2` | The second button inside `detailsForm` |
| `text=OK` | The control whose text is `OK` |
| `text*=part of it` | The control whose text contains `part of it` |
| `type=Button` | A control of that type or derived from it |
| `@Save plan` | By accessible name (Avalonia: `AutomationProperties.Name`) |
| `contacts/item=Ana/deleteButton` | Avalonia: `deleteButton` inside the item of `contacts` whose shown texts contain `Ana` |
| `...#n` | The n-th match of that part |

Open forms are searched newest first, so a dialog's controls are found before the main window's. Without `#n` a
target finds the first match that is shown, so a name repeated in every item of a list finds the shown one. An action
on a control in a docking panel behind another tab, or folded at a window's edge, shows the panel first.

**Items** of lists, combo boxes, tabs, grid rows and cards are named by their text (whole, else part of it), by
`key:<key>`, or by `#n`. In Avalonia an item's text is all the texts it shows, joined by spaces.

Avalonia searches the logical tree, then the visual tree for a part found nowhere in it;
`TreeAsync("visual:name")` gives a control's visual tree.

Prefer names. `text=` and `type=…#n` break when wording or layout changes; recording produces them only when a control
has no name, which is a sign to add one.

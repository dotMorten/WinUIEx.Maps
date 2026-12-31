---
name: winuiex-maps-accessibility
description: Make a WinUIEx.Maps experience usable with Narrator, keyboard navigation, high contrast, larger text and reduced motion. Use when localizing labels or providing accessible alternatives to map-only actions.
---

# Make the map and its results accessible

Give the map a localized `AutomationProperties.Name` describing its purpose,
such as "Nearby stores". Use `AutomationProperties.HelpText` to explain how
to navigate and where to find the same results outside the map.

The map is one tab stop. Individual pins, paths and tile labels are not
independently focusable controls. For a store finder:

1. Bind a keyboard-accessible list to the same store data as the pins.
2. Route list selection and pin taps to the same selection logic. Expose
   details and actions without requiring a pointer, hover or a precise tap.
3. Verify that Tab can leave the map and that Narrator announces the selected
   result. Check arrows for pan, plus/minus for zoom, Shift+Left/Right for
   rotation and Shift+Up/Down for pitch.

Keep `IsTextScaleFactorEnabled` enabled. Check label collisions at 200% text
size. Essential text baked into raster images needs a separate text equivalent.
Set `Map.Language` for Azure labels; choose a localized URL or style separately
for custom providers.

Windows contrast changes don't select a new basemap. For Azure, consider
`MapStyle.HighContrastDark` or `MapStyle.HighContrastLight`. For custom maps,
test the provider's style and overlay contrast together. Don't use color alone
for status. With Windows animations disabled, avoid wrapping camera changes in
app animations that defeat the control's reduced-motion behavior.

[Configuration and testing checklist](../../../docs/configuration-and-accessibility.md) |
[Map elements sample](../../../Samples/MapSample/Samples/Interaction/MapElements/MapElementsPage.xaml.cs)

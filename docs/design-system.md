# Design system

The shared look of the app is in `src/LabManager.App/Design`. A page is put together from these controls and
styles and does not bring its own colours, sizes or status words.

See it all on one page, in both themes, without administrator rights:

```powershell
tools/sample-screenshots.ps1 -Pages Gallery, Gallery:review -OutDir artifacts/screenshots
```

`src/LabManager.App/SampleData/GalleryPage.xaml` is also the place to copy from.

## Controls

XAML namespace: `xmlns:design="using:LabManager.App.Design"`.

| Control | Use it for |
|---|---|
| `PageHeader` | The top of every page: title, one line of summary, the page's actions as its content. `BackText` and `BackPage` add a link back. |
| `SectionHeader` | A heading inside a page, with an optional description and actions. |
| `StatusPill` | Every state. Set `Look` from `Status.Of(...)`, or `Kind` and `Text`. `IsQuiet` leaves out the box, for tables. |
| `ResourceRow` | One resource in a list: glyph, title, subtitle, details (its content), `Status`, `Actions`. Use it in a `ListView` with `LmRowContainerStyle` inside an `LmPanelStyle` border. |
| `ActionButtons` | What can be done to one resource: a button for the next step and a menu for the rest. See [Actions](#actions). |
| `SidePane` | A list or a map with a `DetailPane` beside it. In a narrow window the open pane takes the place of the list. |
| `DetailPane` | What is selected. Its content scrolls below a fixed heading. |
| `CardList` | The parts of what is selected, such as the adapters of a machine or the rules of a security group: `CardItem(title, subtitle, facts, actions, look)`. |
| `MetricCard` | One number that matters, with a note and, with `Used`, a bar. A click opens the page behind it. |
| `FactList` | Labelled values that can be copied. `Fact(label, value, IsCode: true)` for addresses, ids and paths. |
| `EmptyState` | A list or pane with nothing in it: why, and the next step as its content. |
| `JobProgress` | A job, live. Set `JobId`; it shows progress, plan steps, errors and a cancel button. `Finished` tells the page to refresh. |
| `PlanFlow.ReviewAndApplyAsync` | Every change that goes through a change plan: builds it, shows it for review, starts the job. |
| `PlanReview` | The review itself, for a page that shows it without a dialog. |
| `AccessNotice` | Below the header: explains that the page is read-only, with a link to change the level. No room at Manage. Where only some things on the page belong to the area, `What` names them, and `IsNeeded` says whether there are any. |
| `ManageScope` | Around buttons that change something: turns them off below Manage. |
| `LevelPicker` | The access level of an area, with the confirmation for areas that can cost money. |
| `LabMap` (in `LabManager.App.Controls`) | A `LabGraph` as a picture. `NodeSelected` says what was clicked, and `Select(id)` marks a node. |

`Format` writes times, sizes, money and counts. `Show` has the conditions for `x:Bind`:
`Visibility="{x:Bind design:Show.IfText(Address), Mode=OneWay}"`.

## Actions

```csharp
new ResourceActions(
    Main: new ResourceAction("Reconnect", "\uE72C", () => ReconnectAsync(link), CapabilityArea.Hybrid) { IsEnabled = !link.IsUp },
    More:
    [
        ResourceAction.OpenPage("Show on map", "\uE707", "Map", link.NodeId),
        new ResourceAction("Delete…", "\uE74D", () => DeleteAsync(link), CapabilityArea.Hybrid) { StartsGroup = true },
    ]);
```

- Name the area an action changes. The action is disabled while the area is at View and gone while it is off.
  `AlsoNeeds` is a second area with the same effect, for a change that the service refuses without both.
- `OpenPage` leaves the action out where that page is off or already open.
- `Hint` is the tooltip. Say there why an action is disabled.
- An ellipsis means that a question or a form comes first.
- An exception from the action is shown to the user, so do not catch it only to report it.

Build the actions in one place for each kind of resource, as `LabActions` and `MachineActions` do. The list, the
detail pane and the map then offer the same.

## A change, from button to result

```csharp
private async void OnCreateClick(object sender, RoutedEventArgs e)
{
    // Building the plan only reads. The dialog shows that it is working, and why it failed if it does.
    var jobId = await PlanFlow.ReviewAndApplyAsync(XamlRoot, "Create a network", ct => _planner.BuildAsync(wanted, ct));
    if (jobId is not null) Progress.JobId = jobId;
}
```

The review asks for the plan's secrets and for the typed confirmation of a destructive plan. It explains blockers,
warnings, costs and an access level that is too low.

`Dialogs` has the questions for the older operations that do not go through a plan: `ConfirmAsync`,
`ConfirmTypedAsync` for what cannot be undone, and `PromptAsync` for one line of text.

## Styles

| Kind | Styles |
|---|---|
| Text | `LmPageTitleStyle`, `LmSectionTitleStyle`, `LmStrongStyle`, `LmSecondaryStyle`, `LmCaptionStyle`, `LmColumnHeaderStyle`, `LmMonoStyle`, `LmMetricStyle` |
| Surfaces | `LmCardStyle` (padded), `LmPanelStyle` (for lists and maps), `LmInsetStyle` (a quiet box in a card), `LmTagStyle` (a role or type, not a state) |
| Controls | `LmIconButtonStyle`, `LmRowContainerStyle`, `LmSegmentsStyle` with `LmSegmentStyle` (one choice of a few), and WinUI's `AccentButtonStyle` for the one main action |
| Spacing | `LmSpace1` 4, `LmSpace2` 8, `LmSpace3` 12, `LmSpace4` 16, `LmSpace6` 24, `PageContentMargin`, `LmCardPadding`, `LmRowPadding` |

## Colours

`Tokens.xaml` has every colour for light, dark and high contrast. Status brushes are named
`Lm<Status><Role>Brush`, with the statuses Success, Info, Caution, Critical and Neutral and the roles Text, Fill,
Stroke and Solid. Use them with `{ThemeResource}`.

A state never depends on colour alone. In high contrast all states have the same colour, and only the glyph and the
word tell them apart. A new colour goes into all three themes; a test checks that.

## Things to know

- One main action per page and per row. Everything else goes into a menu, destructive actions last.
- Do not give a XAML type a public property whose type has `required` members, such as `ChangePlan`. The XAML
  compiler generates code that creates the type, and that code does not compile. Make the property internal.
- `App.Jobs` knows every job, and `App.Host` every lab and machine of this host. Show what they have at once, and
  again on `Updated`. Do not add another timer or load your own copy.
- The window tells the user how a job ended, whichever page started it. A page does not repeat that. It listens to
  `JobProgress.Finished` or `App.Jobs.Finished` when it has something to reload.
- `App.Notify` shows a short message over any page. Use an `InfoBar` on the page for what stays true.
- Bring a list up to date with `ListSync.Sync`, and derive its rows from `ObservableItem`. The selection and the
  scroll position then survive a refresh.
- Give a row type a `ToString`. That is what a screen reader says for the row.
- Override `FeatureModule.GetPaletteItems` so that Ctrl+K finds your resources and actions, and
  `FeatureModule.GetAttentionItems` so that Home says when one of them needs the user.
- Look at a page at View and at Off as well: `tools/sample-screenshots.ps1 -Pages Labs -Levels Labs=View`.

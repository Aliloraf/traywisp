# JSON output protocol

This document specifies version 1 of TrayWisp's JSON output protocol: how a plugin selects it, the exact shape of its document, its limits, its diagnostics and how it is shown.

**Status (Phase 10).** Implemented and tested in `TrayWisp.Core/Output`, used by the execution engine, the scheduler, `traywisp run`, `traywisp validate-output`, the tray and the status bar.

The JSON protocol exists **alongside** the text format of [output-protocol.md](output-protocol.md), which is unchanged. Both produce the same immutable model (`PluginOutput`), and everything after parsing — publication, the retained-output budget, action provenance, confirmations, trust checks — is the same code for both. Related documents: [plugin-authoring.md](plugin-authoring.md) (how to write a plugin), [plugin-compatibility.md](plugin-compatibility.md) (SwiftBar, xbar and the text format), [output-actions.md](output-actions.md) (how actions are carried out), [status-bar.md](status-bar.md#visuals) (how visuals are drawn).

## Contents

- [Example](#example)
- [Selecting the protocol](#selecting-the-protocol)
- [Versions](#versions)
- [The document](#the-document)
- [Titles](#titles)
- [Menu entries](#menu-entries)
- [Formatting](#formatting)
- [Visuals](#visuals)
- [Actions](#actions)
- [Numbers](#numbers)
- [Text and Unicode](#text-and-unicode)
- [Strictness](#strictness)
- [Limits](#limits)
- [Diagnostics](#diagnostics)
- [JSON Schema](#json-schema)
- [How it is shown](#how-it-is-shown)
- [Implementation](#implementation)
- [Security](#security)
- [Limitations](#limitations)

## Example

```text
TRAYWISP-JSON/1
{
  "titles": [
    {
      "text": "CPU 24%",
      "format": { "color": "#86EFAC", "tooltip": "Processor utilization" },
      "visual": { "icon": "cpu", "progress": 24 }
    }
  ],
  "items": [
    {
      "type": "item",
      "text": "Processor information",
      "children": [ { "type": "item", "text": "Average utilization: 24%" } ]
    },
    { "type": "separator" },
    { "type": "item", "text": "Refresh now", "action": { "type": "refresh" } }
  ]
}
```

## Selecting the protocol

A plugin selects the protocol **explicitly, with its first line**:

```text
TRAYWISP-JSON/1
```

- The marker is the first physical line of standard output, exactly: upper case, nothing before or after it. Only one leading byte order mark may precede it. It ends with LF or CRLF. Everything after it is one JSON document; JSON white space (space, tab, CR, LF) around the document is allowed, anything else is not.
- **The JSON protocol is never guessed.** Output that merely looks like JSON (a text plugin may print a line starting with `{`) is parsed as text, as it always was, with the warning `TW417`.
- **A marked output is never text.** If the version is not supported, the document is missing, malformed, cut off, followed by anything, or breaks any rule below, the whole output is rejected. There is no fallback to the text parser, and nothing that came before the problem is shown.
- **One document.** No second document, no streaming frames, no text before or after it. A line before the marker (a log line, a blank line) means that the output is *not marked*, and it is parsed as text: print nothing to standard output before the marker. Diagnostics of your own belong on standard error, which is never part of the document.

**Compatibility.** The prefix `TRAYWISP-JSON/` is reserved at the very start of output. A text plugin whose first title begins with exactly these characters is no longer parsed as text: it is rejected (`TW450`), or parsed as JSON if its first line is the marker. Anywhere else (a later line, another case, after a space) the characters mean nothing.

`PluginOutputProtocol.Parse` is this dispatcher. `PluginOutputParser.Parse` is still the text parser alone, unchanged.

## Versions

The version is the number in the marker, and nothing else: the document has no version property. Version 1 is the only one. Any other text after `TRAYWISP-JSON/` (`2`, `01`, `1.0`, a trailing space) is an unsupported version (`TW450`). What version 1 accepts will not change; new properties come with a new version and a new marker.

The version of the protocol is not the `schemaVersion` of the CLI's reports ([cli.md](cli.md#json-output)), which describes what `traywisp … --json` prints.

## The document

One JSON object. All names are lower camelCase and **case-sensitive**.

| Property | Type | Required | Default | Meaning |
| --- | --- | --- | --- | --- |
| `titles` | array of [titles](#titles) | no | `[]` | What is shown in the status area, in order. At most 64. |
| `items` | array of [menu entries](#menu-entries) | no | `[]` | The menu, in order. |

`{}` is valid, empty output. Properties may be in any order, here and everywhere below. `null` is never accepted.

## Titles

| Property | Type | Required | Default |
| --- | --- | --- | --- |
| `text` | string: a visible label | **yes** | |
| `format` | [format](#formatting) | no | no formatting |
| `visual` | [visual](#visuals) | no | none |
| `action` | [action](#actions) | no | none |
| `disabled` | boolean | no | `false` |
| `checked` | boolean | no | `false` |
| `showInDropdown` | boolean | no | `true` |

A title has no `type` and no `children`. `showInDropdown: false` keeps it out of the menu, like `dropdown=false` in the text format.

## Menu entries

An **item**:

| Property | Type | Required | Default |
| --- | --- | --- | --- |
| `type` | `"item"` | **yes** | |
| `text` | string: a visible label | **yes** | |
| `format` | [format](#formatting) | no | no formatting |
| `action` | [action](#actions) | no | none |
| `disabled` | boolean | no | `false` |
| `checked` | boolean | no | `false` |
| `children` | array of menu entries | no | `[]` (no submenu) |

A **separator** is exactly `{ "type": "separator" }`, without any other property.

- Menu entries have no `visual` and no `showInDropdown` (version 1): both are rejected there, not ignored.
- An item with at least one child cannot have an action, and neither can a disabled item or title. Such a document is **rejected** (`TW462`); the text format removes the action instead.
- Top-level entries have depth 0; the deepest has depth 8.

## Formatting

`format` is an object. Every property is optional; `{}` is no formatting. The values and their effect are those of the text format's parameters ([output-protocol.md](output-protocol.md#formatting-parameters)); both create the same `TextFormat`.

| Property | Type and range | Default |
| --- | --- | --- |
| `color` | a colour (string), or `{ "light": colour, "dark": colour }` with both | the surface's own |
| `font` | string, 1–128 characters: a font family name, without control or bidirectional characters | the surface's own |
| `size` | [number](#numbers) from 1 to 256 (points) | the surface's own |
| `length` | whole number from 1 to 1,024, without fraction or exponent: the most user-perceived characters to display | all |
| `trim` | boolean: remove surrounding white space for display | `true` |
| `tooltip` | string, at most 4,096 characters; one that shows nothing is absent | none |

A **colour** is `#RGB`, `#RRGGBB` (either case) or one of the 148 CSS colour names (ASCII case-insensitive). No alpha, no functions, no `light,dark` string.

A font name is a hint that is only ever compared with the names of installed families. Nothing is downloaded or loaded from a file, and no text is interpreted as markup.

## Visuals

`visual` adds decoration to a **title**. It is data: it has no action, takes no input, and never replaces the label, which must say what matters on its own.

| Property | Type and range |
| --- | --- |
| `icon` | the name of a built-in icon |
| `progress` | [number](#numbers) from 0 to 100 (percent) |
| `badge` | string: 1–24 characters that show something, without control characters, line separators or bidirectional controls |
| `sparkline` | array of 2 to 64 [numbers](#numbers) from 0 to 100, oldest first |

A visual has an `icon`, or **at most one** of `progress`, `badge` and `sparkline`, or both. An empty visual and a combination of several values are rejected (`TW459`).

**Icons:** `cpu`, `memory`, `battery`, `charging`, `clock`, `calendar`, `network`, `wifi`, `disk`, `temperature`, `activity`, `notification`, `warning`, `check`.

- The set is fixed. Each icon is a simple shape drawn in code for TrayWisp (no third-party artwork). No image, font, SVG path, address or file is ever loaded from output.
- Icons have no meaning to TrayWisp. `warning` and `check` are what the *plugin* says, never a statement by TrayWisp about the plugin's trust or state. TrayWisp's own glyph (the diamond) is not among them.
- `progress` is only a picture: nothing is inferred from labels, and it is not checked against the label.
- `sparkline` is complete in every output: TrayWisp keeps no history and never adds samples. The scale is always 0 to 100, so a plugin normalizes its own values.

## Actions

`action` is an object with a `type` and exactly the properties of that type. Anything else is rejected, so an action never has two targets or an unknown instruction. The types are those of the text format, checked by the same code.

| Type | Properties | Meaning |
| --- | --- | --- |
| `refresh` | none | Run this plugin again. |
| `url` | `url` (string, **required**), `refreshAfter` (boolean, default `false`) | Open an `http` or `https` URL. |
| `command` | `executable` (string, **required**), `arguments` (array of at most 32 strings, default `[]`), `refreshAfter` (boolean, default `false`) | Start a program with exactly these arguments. |

```text
TRAYWISP-JSON/1
{
  "items": [
    { "type": "item", "text": "Open", "action": { "type": "url", "url": "https://example.com/", "refreshAfter": false } },
    {
      "type": "item",
      "text": "Edit notes",
      "action": {
        "type": "command",
        "executable": "C:\\Windows\\System32\\notepad.exe",
        "arguments": ["C:\\Users\\Example\\Documents\\notes.txt"]
      }
    }
  ]
}
```

- **URLs** meet every rule of [output-protocol.md](output-protocol.md#urls): absolute, `http`/`https`, a host, no user information, only characters RFC 3986 allows, well-formed percent escapes. The exact text is kept and handed off.
- **Executables** are kept exactly: never split, trimmed, expanded or resolved. They must not be empty, have surrounding white space, or contain control or bidirectional characters. Acceptance by the parser does not mean the program can be started: only a fully qualified local `.exe` path can ([output-actions.md](output-actions.md#supported-targets)).
- **Arguments** are separate values with exact boundaries; empty ones are kept. No shell sees them. Control and bidirectional characters reject the document.
- There is no terminal preference, no refresh of other plugins, no list of actions, and no other type.

An action is a **request**. It belongs to the exact published output it came from, and activating it needs the user's click, a confirmation for links and programs, and a fresh trust check ([output-actions.md](output-actions.md)).

## Numbers

Four values are numbers: `size`, `progress`, each sample of `sparkline`, and `length`. A number is at most 32 characters long, as it is written.

- **`length` is a whole number in plain digits**: no fraction, no exponent (`1.0` and `1e1` are rejected).
- **The others may have a fraction and an exponent** (`24.5`, `2.45e1`, `2450E-2`). There is no limit on an exponent other than the length of the number.
- **The range is exact.** It is checked on the decimal number as it is written, with exact arithmetic, *before* anything is rounded. `100`, `100.000`, `1e2` and `1000000e-4` are 100 and accepted as a `progress`; `100.000000000000001` and `1.00000000000000001e2` are more than 100 and rejected, although the nearest binary number is 100. Likewise `0.99999999999999999` and `256.000000000000001` as a `size`.
- **No negative value is ever accepted**, however small: `-1e-400` is less than zero and rejected. Zero is accepted with any sign and exponent (`-0`, `0e999999999999`) and is an ordinary zero, where the range includes it.
- **Only then is an accepted number rounded**, to the nearest IEEE 754 binary64 value, which is all that is kept: `99.999999999999999999999` is in the range and becomes 100. A positive number too small for binary64 (`1e-400`) is in the range of `progress` and `sparkline` and becomes 0. More than about 15 significant digits are never useful.

A number outside of its range is `TW458` (`size`, `length`) or `TW459` (`progress`, `sparkline`), and a number that is too long is `TW458`; like every problem, it rejects the whole document. The check takes the same small amount of work and memory for every number: an exponent is never expanded.

The text format's `size=` has its own, narrower syntax (at most two decimals, no exponent) and is unchanged.

## Text and Unicode

- **Encoding** is the engine's: UTF-8, or UTF-16 with a byte order mark, decoded strictly ([execution-engine.md](execution-engine.md#output-encoding)).
- JSON escapes are the only escapes. Nothing of the text format is interpreted in a JSON string: no `|` parameters, no `\|`, no leading `--`.
- **Unpaired UTF-16 surrogates**, literal or as `\uD800`-style escapes, anywhere in the document (also in names), reject it (`TW461`).
- **Labels and tooltips** are converted like the text format's: a tab becomes a space; other control characters, U+2028 and U+2029 become U+FFFD; directional formatting characters are removed. A label or tooltip with replaced or removed characters is reported once, as a warning (`TW420`), and does not reject the document; a tab that became a space is **not** reported, in either format. (Literal control characters below U+0020 are not allowed in JSON strings at all.) A label that shows nothing rejects the document (`TW413`).
- **Action values, font names and badges** are never changed: unsafe characters reject the document.
- Lengths are in UTF-16 code units after decoding the escapes.

## Strictness

The text format keeps what it can: it drops a bad line, ignores a bad parameter, suppresses a bad action. **The JSON protocol does not.** A document is accepted completely or not at all, and the first problem found rejects it. A program wrote the document, so a problem in it is a bug in the plugin, and guessing what a malformed structure meant could show a wrong menu or a wrong action.

| Situation | Text format | JSON version 1 |
| --- | --- | --- |
| Syntax error | the line's parameters are ignored | rejected (`TW451`) |
| Comments, trailing commas, a second value | — | rejected (`TW451`) |
| Unknown name | ignored, or the line's action is suppressed | rejected (`TW455`) |
| Repeated name, in any spelling (`"te\u0078t"` is `"text"`) | the parameter is invalid | rejected (`TW454`) |
| Wrong type, `null`, `"true"` for a boolean, `"1"` for a number | — | rejected (`TW456`) |
| Missing required name | the line is dropped | rejected (`TW457`) |
| Invalid colour, size, length, font | ignored | rejected (`TW458`) |
| Invalid URL, executable, arguments | no action | rejected (`TW440`, `TW441`, `TW442`) |
| Action of a disabled item or of a parent | removed (`TW445`, `TW415`) | rejected (`TW462`) |
| Empty or invisible label | the line is dropped | rejected (`TW413`) |
| Too deep | dropped | rejected (`TW411`) |
| Unsafe characters in a label or tooltip | replaced or removed (`TW420`, once per value) | the same |
| A tab in a label or tooltip | a space, without a warning | the same (written `\t`) |

## Limits

All limits are checked while reading, before anything larger is created.

| Limit | Value | When exceeded |
| --- | --- | --- |
| Captured standard output | 1 MiB | the run fails (engine) |
| Input length, in UTF-16 code units, with marker and byte order mark | 262,144 | `TW400` |
| Nesting of objects and arrays (the top-level object is the first level) | 32; a valid document has at most 21 | `TW452` |
| Menu depth (top level is 0) | 8 | `TW411` |
| Titles | 64 | `TW402` |
| Menu entries, separators included, at all levels | 2,048 | `TW403` |
| Properties per object | the documented ones, each once (at most 7) | `TW455`, `TW454` |
| Label, tooltip | 4,096 | `TW458` |
| URL, executable, each argument | 4,096 | `TW458` |
| Arguments | 32 | `TW442` |
| Font name | 128 | `TW458` |
| Badge | 24 | `TW459` |
| Sparkline samples | 2–64 | `TW459` |
| Length of a number, in characters | 32 | `TW458` |
| Size (exactly, see [Numbers](#numbers)) | 1–256 | `TW458` |
| Progress, each sample (exactly) | 0–100 | `TW459` |
| Diagnostics | 256 | summarized (`TW404`) |

The text format's limits on lines (4,096 lines of 16,384 characters) do not apply: a document may be one long line. Visuals are bounded by these limits to one object, 24 code units and 64 numbers per title; they count against the scheduler's retained-output budget ([scheduling.md](scheduling.md#output-publication)).

## Diagnostics

Every failure has exactly one reason: the last diagnostic, an error, with the line and column where it was found. **Lines are lines of the whole output** (the marker is line 1, so a document starts on line 2), and columns are UTF-16 code units, one-based, as for the text format. A missing property and an invalid combination are reported where their object starts; `MenuItem.Line` is the line its object starts on, so entries on one line share it. `TW450` names line 1; `TW400`, `TW405` and a literal unpaired surrogate have no position.

Messages never repeat anything from the document: not a label, a value, or a name.

| Code | Name | Meaning |
| --- | --- | --- |
| TW450 | UnsupportedProtocolVersion | The first line starts with `TRAYWISP-JSON/` but is not exactly `TRAYWISP-JSON/1`. |
| TW451 | MalformedJson | What follows the marker is not exactly one well-formed JSON document, or there is none. |
| TW452 | JsonDepthExceeded | Objects and arrays are nested deeper than 32 levels. |
| TW453 | InvalidJsonStructure | The document is not an object. |
| TW454 | DuplicateProperty | A name occurs twice in one object. |
| TW455 | UnknownProperty | A name is unknown, or not allowed in this object. |
| TW456 | InvalidPropertyType | A value has the wrong JSON type. |
| TW457 | MissingProperty | A required name is missing. |
| TW458 | InvalidPropertyValue | A value is out of range, too long, or not one of the accepted ones. |
| TW459 | InvalidVisual | A visual is empty, has several values, or an invalid value. |
| TW460 | UnsupportedIcon | Not the name of a built-in icon. |
| TW461 | InvalidUnicode | An unpaired UTF-16 surrogate, literal or escaped. |
| TW462 | InvalidStructuredAction | An unknown action type, a property of another type, or an item that cannot have an action. |

Shared with the text format, here always fatal errors: `TW400`, `TW402`, `TW403`, `TW405`, `TW411`, `TW413`, `TW440`, `TW441`, `TW442`; and the warnings `TW404` and `TW420`. `TW417` keeps its meaning: unmarked output that looks like JSON and was parsed as text.

Syntax, depth and escapes are checked first, over the whole document, so a document with a syntax error is malformed whatever else is wrong with it.

## JSON Schema

[`schemas/plugin-output-v1.schema.json`](../schemas/plugin-output-v1.schema.json) describes the document in JSON Schema 2020-12, for editors and for checking a plugin's output during development. **The marker line is not part of the document the schema describes**: strip it first.

TrayWisp does not use the schema, at run time or otherwise, and loads no schema from anywhere; **its parser decides.** Tests compare the schema's names, enumerations and bounds with the parser's and apply both to the same documents, but the two are not claimed to be equivalent. The schema cannot express, or does not try to:

- repeated names (most schema tools see only the last one);
- the marker, the input length and the nesting depth;
- the menu depth and the number of entries over all levels;
- lengths in UTF-16 code units (JSON Schema counts code points, so it accepts some longer strings);
- visibility of labels and badges, unsafe characters in action values, badges and fonts, unpaired surrogates;
- the exact URL rules (it only checks the scheme) and the list of colour names;
- that `length` is written without a fraction or an exponent (`1.0` is an integer for JSON Schema);
- that a number has at most 32 characters. The schema's `minimum` and `maximum` mean the same exact ranges as TrayWisp's, but a validator that converts numbers to binary64 first (as most do) accepts some numbers just outside of them;
- whether an action may be carried out.

## How it is shown

| Surface | Labels, menus, actions | Visuals |
| --- | --- | --- |
| Status bar | like text output ([status-bar.md](status-bar.md#widgets)) | drawn beside the label where there is room ([status-bar.md](status-bar.md#visuals)); in words in the tooltip and the accessible name |
| Notification area | like text output | the first title's value in the icon's tooltip, after the label and unless the label contains it: `CPU (24%)`, `Mail (3)`, `Load (latest 42)`; the icon itself never changes |
| Menus | like text output | a title's value in the entry's tooltip (`progress 24%`, `badge "3"`, `sparkline of 8 values (0 to 100): latest 24, lowest 3, highest 61`) |
| `traywisp run`, `validate-output` | like text output | `visual: icon cpu, progress 24%`, and a `visual` object with `--json` |

The management window shows no plugin output, only codes of diagnostics.

## Implementation

```text
PluginOutputProtocol.Parse(text, isTruncated)        Core, pure, never throws
→ truncated, or over the input limit                 rejected (TW405, TW400), whatever it is
→ unmarked                                           PluginOutputParser.Parse (text format, unchanged)
→ reserved prefix, other version                     rejected (TW450)
→ TRAYWISP-JSON/1                                    JsonOutputParser
     1. well-formed UTF-16?            then one UTF-8 copy (at most 3 bytes per code unit)
     2. pass 1, Utf8JsonReader:        syntax, depth, escapes, length of numbers
     3. pass 2, Utf8JsonReader:        exactly the documented shape, with every limit → PluginOutput
→ PluginOutputParseResult: Status, Output (Empty when Failed), Diagnostics, Protocol
```

- `Utf8JsonReader` reads a fixed buffer; there is no `JsonDocument`, no deserializer, no reflection and no regular expression. Both passes are linear. The second recurses once per menu level, at most nine times.
- The model keeps decoded strings and numbers only. The document, its UTF-8 copy and every JSON type are gone when the parser returns.
- `OutputTitle.Visual` is the one addition to the model: an `OutputVisual` that cannot be constructed outside of Core and whose constructor refuses everything the protocol does. Titles and items are objects of their own, also when they are equal, so an action binding's identity check works as for text.
- The URL, executable, argument, colour, font and text rules are the text parser's own functions. Ranges of numbers are checked by `JsonNumber`: it compares the significant digits and the decimal exponent of the token with the bounds, and converts afterwards.

## Security

- **Output is untrusted**, also when it is well-formed: a plugin may print data it fetched. Nothing in a document is evaluated, loaded, resolved or run. See [security.md](security.md#output-parsing-implemented).
- **No ambiguity.** The protocol is chosen by an exact first line, a rejected document is never reinterpreted, and two spellings of a name, two targets of an action or two values of a visual are rejected rather than resolved.
- **No partial output.** A document is published whole, from a complete, successful run only. A valid document printed before a timeout, a cancellation, an overflow or a nonzero exit is discarded like any other output.
- **Visuals cannot imitate TrayWisp.** They are drawn from fixed shapes in the label's colour, inside the title's own place, never in TrayWisp's accent colour or with its glyph, and badges are filled while TrayWisp's controls are outlined. A label can still *say* anything; the tooltip names the plugin.
- **Acceptance authorizes nothing.** It means the document is well-formed, not that its plugin is safe or that its actions may be carried out.

## Limitations

- Visuals on titles only; no images, no custom icons, no colours of their own, no animation.
- No streaming and no partial updates: every run prints everything.
- Homoglyphs and zero-width characters inside visible text are not detected, as for text.
- A `\u0000`-style escaped control character in a label is accepted and shown as U+FFFD.

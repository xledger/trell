# App HTML policy

An app's `handleAppRequest` handler returns HTML. Before a browser sees it, the host removes everything this policy does not allow. The files here define the policy in a form that any language can load, so that `trell dev` and a production host written in another language remove exactly the same things.

| File | What it holds |
|---|---|
| `app-html-policy.json` | The allowlist: elements, attributes, classes, and the image rules. |
| `platform.css` | The stylesheet that defines the allowed classes. The host inlines it in every app page. |
| `app-html-corpus.json` | Inputs and the output an implementation must produce for each. |

Trell's implementation is `Trell/Apps/AppHtmlSanitizer.cs`. It parses with AngleSharp, which follows the HTML5 parsing algorithm. Another implementation should also use a parser that builds the same tree a browser builds, and must pass every case in the corpus.

## `app-html-policy.json`

```json
{
  "format": "trell-app-html-policy/1",
  "elements": ["div", "p", "img"],
  "dropWithContent": ["script", "style"],
  "removeWithoutAttributes": ["span", "input"],
  "requiredAttributes": { "img": ["src"] },
  "classes": ["app-card"],
  "attributes": [
    { "names": ["id", "for"], "elements": ["label", "input"], "pattern": "[A-Za-z][A-Za-z0-9_.-]{0,63}" }
  ],
  "publicResources": { "extensions": ["png", "svg"], "maxBytes": 2097152 }
}
```

- `format` names this version of the format. A reader must refuse any other value.
- `elements` lists the HTML elements that may stay. Names are lowercase. An element that is not listed is removed, but its children stay in its place, after the policy is applied to them. Elements outside the HTML namespace (inside `<svg>` or `<math>`) never stay.
- `dropWithContent` lists elements that are removed together with everything inside them. It wins over `elements`.
- `removeWithoutAttributes` lists elements that are removed, keeping their children, when none of their attributes survive.
- `requiredAttributes` maps an element to attributes it must keep. If one of them is removed or missing, the element is removed, keeping its children.
- `classes` lists the class names an app may use. `platform.css` defines each of them.
- `attributes` lists rules. Each rule names attributes (`names`), the elements they may appear on (`elements`, each of which must be in `elements`), and exactly one way to judge the value:
  - `"any": true` keeps any value.
  - `"pattern": "<regex>"` keeps the value when the whole value matches. Patterns use only syntax that Java and .NET regular expressions read the same way: character classes, `{m,n}`, `?`, `*`, `+`, `|`, and groups.
  - `"values": [...]` keeps the value when it is one of the listed values. With `"ignoreCase": true`, the comparison ignores ASCII case and the kept value is written in lowercase.
  - `"classList": true` keeps the value when it holds at least one class and every class, split on HTML whitespace, is in `classes`. Otherwise the whole attribute goes.
  - `"boolean": true` keeps the attribute and sets its value to its own name, as in `checked="checked"`. In HTML any value means true, so this changes nothing for the browser, and every implementation writes the same output.
  - `"publicResource": true` keeps the value only when it is exactly, character for character, the URL of an image in the worker's public resources directory: the host's URL prefix followed by the file's path. Anything else, including the same URL with a query string or a different case, is removed.

  No two rules may cover the same attribute on the same element. A reader must refuse a file where they do. An attribute that no rule covers on its element is removed, as are all comments.
- `publicResources` says which files in `.trell/resources/public` an app may show as images: those whose extension, compared in lowercase, is in `extensions`, and whose size is at most `maxBytes`. A `publicResource` URL must name one of these files.

## `app-html-corpus.json`

```json
{
  "format": "trell-app-html-corpus/1",
  "publicResources": {
    "prefix": "https://assets.example.test/w/1/public/",
    "files": ["logo.png"]
  },
  "cases": [
    { "name": "script goes with its content", "input": "<p>a</p><script>x</script>", "expected": "<p>a</p>" }
  ]
}
```

- `publicResources` sets up the image check for every case: the URLs that count as public resources are `prefix` followed by each entry in `files`.
- Each case gives an app's HTML as `input`, and as `expected` the HTML the sanitizer must produce. Case names are unique.

Implementations serialize HTML differently. One writes `<br>` and another `<br />`; one escapes `=` in text and another does not. So a test must not compare strings. It must compare trees:

1. Parse `expected` and the sanitizer's output as the content of a `<body>` element, with an HTML5 parser.
2. Join adjacent text nodes.
3. The two trees must have the same nodes in the same order: the same element names, the same attributes with the same values (the order of attributes does not matter), and the same text after character references are decoded.

`Trell.Test/Apps/AppHtmlCorpusTest.cs` does this. It also checks that sanitizing the output again changes nothing.

To change the policy, change `app-html-policy.json`, add corpus cases that show the change, and update every implementation that loads these files.

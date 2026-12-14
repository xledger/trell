# App HTML policy

An app's `handleAppRequest` handler returns HTML. Before a browser sees it, the host removes everything this policy does not allow. The files here define the policy in a form that any language can load, so that `trell dev` and a production host written in another language remove the same things.

| File | What it holds |
|---|---|
| `app-html-policy.json` | The allowlist: elements, attributes, classes, and the image rules. |
| `platform.css` | The stylesheet that defines the allowed classes. The host inlines it in every app page. |
| `app-html-corpus.json` | Inputs and the output an implementation must produce for each. |

The reference implementation is the OWASP Java HTML Sanitizer (`HtmlPolicyBuilder`), built from `app-html-policy.json` with nothing added but what this file describes. Every `expected` output in the corpus is what the reference produced. Trell's own implementation is `Trell/Apps/AppHtmlSanitizer.cs`; where it differs from the reference, the corpus says so case by case.

## `app-html-policy.json`

```json
{
  "format": "trell-app-html-policy/1",
  "elements": ["div", "p", "span", "img"],
  "removeWithoutAttributes": ["span"],
  "requiredAttributes": { "img": ["src"] },
  "classes": ["app-card"],
  "attributes": [
    { "names": ["id", "for"], "elements": ["div", "span"], "pattern": "[A-Za-z][A-Za-z0-9_.-]{0,63}" }
  ],
  "limits": { "elements": 10000, "openFormattingElements": 8 },
  "publicResources": { "extensions": ["png", "svg"], "maxBytes": 2097152 }
}
```

- `format` names this version of the format. A reader must refuse any other value, and any key it does not know.
- `elements` lists the HTML elements that may stay. Names are lowercase.
- `removeWithoutAttributes` lists elements that are removed, keeping their content, when none of their attributes survive.
- `requiredAttributes` maps an element to attributes it must keep. If one of them is removed or missing, the element is removed, keeping its content.
- `classes` lists the class names an app may use. `platform.css` defines each of them.
- `attributes` lists rules. Each rule names attributes (`names`), the elements they may appear on (`elements`, each of which must be in `elements`), and exactly one way to judge the value:
  - `"any": true` keeps any value.
  - `"pattern": "<regex>"` keeps the value when the whole value matches. Patterns use only syntax that most regex engines read the same way: character classes, `{m,n}`, `?`, `*`, `+`, `|`, and groups.
  - `"values": [...]` keeps the value when it is one of the listed values. With `"ignoreCase": true`, the comparison ignores the case of the ASCII letters A to Z only, and the kept value is written with those letters in lowercase.
  - `"classList": true` keeps the value, unchanged, when it holds at least one class and every class, split on HTML whitespace (space, tab, line feed, form feed, carriage return), is in `classes`. Otherwise the whole attribute goes.
  - `"publicResource": true` keeps the value only when it is exactly, character for character, the URL of an image in the worker's public resources directory: the host's URL prefix followed by the file's path. Anything else, including the same URL with a query string or a different case, is removed. The host's prefix must be an absolute `https:` or `http:` URL, so that only such URLs can match. An implementation that keeps any value in its set of URLs, as the reference does, would keep a relative or protocol-relative URL if the set held one.

  No two rules may cover the same attribute on the same element. A reader must refuse a file where they do. An attribute that no rule covers on its element is removed.
- `limits` says how large a page may be. Both limits are optional, and each is a whole number above zero. A page over either limit is refused whole: the host shows an error page in its place and none of the app's HTML. [Limits](#limits) says how to count.
  - `elements` is the most elements the sanitized page may hold.
  - `openFormattingElements` is the most formatting elements that may be open at once.
- `publicResources` says which files in `.trell/resources/public` an app may show as images: those whose extension, compared in lowercase, is in `extensions`, and whose size is at most `maxBytes`. A `publicResource` URL must name one of these files.

## What happens to everything else

These rules are not in the file. They are what the reference does with any policy, and an implementation must do the same.

- An element that is not in `elements` goes, but its content stays in its place, after the policy is applied to it. This holds inside `<svg>` and `<math>` too: their elements are treated like any other element that is not allowed.
- Comments, doctypes, and processing instructions go.
- The content of `<script>`, `<style>`, `<iframe>`, and `<title>` is read as text up to the matching end tag, whatever it looks like, and goes with the element.
- The content of `<xmp>`, `<listing>`, and `<plaintext>` is read the same way, but stays as text. For `<plaintext>`, that is everything after the start tag. The content of `<textarea>` is read as text too, with character references decoded.
- These elements go, and so does any text directly inside them or inside other removed elements within them: `<noscript>`, `<nostyle>`, `<noembed>`, `<noframes>`, `<object>`, `<frame>`, `<frameset>`. An allowed element inside one keeps its own text.
- An attribute written without a value takes its own name as its value: `<input checked>` becomes `<input checked="checked">`.
- Character references in text and attribute values are decoded, then the output is escaped again.
- These characters go from text and attribute values, before a rule judges the value, whether they are written as they are or as a numeric character reference such as `&#0;`: U+0000 to U+001F other than tab, line feed, and carriage return; U+007F to U+009F; U+FDD0 to U+FDEF; the last two code points of each plane, U+FFFE and U+FFFF up to U+10FFFE and U+10FFFF; and a surrogate without its pair. U+FFFD stays, and so does a reference to a number above U+10FFFF, which becomes U+FFFD. A reference to 128 through 159 means the Windows-1252 character, as in a browser: `&#128;` is `€`.
- A start tag of `<html>`, `<head>`, or `<body>` closes every element open in the output.
- The end tag of any heading, `</h1>` to `</h6>`, closes whichever heading is open.
- A `<` or `</` at the very end of the input stays as text.

## Limits

A browser does more work than the size of a page suggests. When a paragraph, list item, or other block ends with a formatting element such as `<b>` still open, the browser opens that element again in the content that follows. So a page with 100 formatting elements left open and 10,000 paragraphs after them becomes a million elements in the browser, from a few kilobytes of HTML. The two limits bound both numbers, and both can be counted without building a tree.

- The elements counted for `elements` are those in the sanitized output: every element the policy keeps, and every element the implementation adds, such as a `<tbody>`. A formatting element counts once however many times a browser would open it again.
- The formatting elements are the ones HTML defines: `a`, `b`, `big`, `code`, `em`, `font`, `i`, `nobr`, `s`, `small`, `strike`, `strong`, `tt`, and `u`. Only those the policy keeps count. One is open from its start tag to its end tag, so the number open at an element is the number of formatting elements among that element and the elements around it. A page is over `openFormattingElements` when that number is above the limit anywhere in the sanitized output.

With the limits in this policy, a browser builds at most about 90,000 elements from a well-formed page: 10,000 elements, each inside at most 8 reopened formatting elements.

Implementations agree on which pages are over a limit when the HTML is well formed. For misnested HTML they can differ, as their output does: each counts its own output. The corpus has cases for `openFormattingElements`. It has none for `elements`, because of their size; test that limit with a page of 10,000 `<br>` elements, which is kept, and one of 10,001, which is refused.

What the error page says is up to the host. Trell's says which limit the page passed, and `trell dev` adds advice for the developer.

## `app-html-corpus.json`

```json
{
  "format": "trell-app-html-corpus/1",
  "publicResources": {
    "prefix": "https://assets.example.test/w/1/public/",
    "files": ["logo.png"]
  },
  "cases": [
    { "name": "script goes with its content", "input": "<p>a</p><script>x</script>", "expected": "<p>a</p>" },
    {
      "name": "table cell on its own",
      "input": "<td>x</td>",
      "expected": "<table><tbody><tr><td>x</td></tr></tbody></table>",
      "trellOutput": "",
      "divergence": "The reference builds a table around a cell that is outside a table. Trell removes the cell and its content."
    }
  ]
}
```

- `publicResources` sets up the image check for every case: the URLs that count as public resources are `prefix` followed by each entry in `files`.
- Each case gives an app's HTML as `input`, and as `expected` the HTML the reference produced, exactly as it wrote it. Case names are unique.
- A case with `rejected` in place of `expected` is a page that is over a limit. `rejected` names the limit as the policy file does, `elements` or `openFormattingElements`, and an implementation must refuse the page for that limit.
- A case with `trellOutput` is one where Trell's output differs from the reference's, and `divergence` says why. Trell must produce `trellOutput`, and it must keep nothing the reference removes: every element in `trellOutput` must appear in `expected` with at least the same attributes, and its text, ignoring whitespace, must appear in `expected` in the same order.

Implementations serialize HTML differently. One writes `<br>` and another `<br />`; one escapes `=` in text and another does not. So a test must not compare strings, except that the reference may compare its own output with `expected` directly. Others must compare trees:

1. Parse `expected` and the sanitizer's output as the content of a `<body>` element, with an HTML5 parser.
2. Join adjacent text nodes.
3. The two trees must have the same nodes in the same order: the same element names, the same attributes with the same values (the order of attributes does not matter), and the same text after character references are decoded.

`Trell.Test/Apps/AppHtmlCorpusTest.cs` does this. It also checks that sanitizing the output again changes nothing.

## Where Trell differs from the reference

The reference balances tags with its own rules. Trell builds the tree a browser builds, from the tags that survive the policy. The two agree on well-formed HTML. They differ in these cases, each of which the corpus shows:

- A list item, option, or table part (`<caption>`, `<tr>`, `<td>`, and so on) outside its list, select, or table. The reference builds the missing parent around it. Trell keeps a list item in place, as a browser does, and removes an option or table part with its content.
- Text directly inside a table, outside any cell. The reference moves it out of the table and splits the table. Trell removes the text.
- Misnested tags, such as `<b><p>x</b>y</p>`. Each side nests them its own way.
- An unfinished comment or declaration at the end of the input, such as `<!` or `<!-`. The reference keeps it as text. Trell reads it as a comment, as a browser does, and removes it.
- A repeated attribute. The reference tries each copy until one passes; Trell reads only the first, as a browser does.
- Elements the reference puts inside a `<select>` that a browser would not keep there. Trell leaves them outside the select.
- Deep nesting. The reference removes an element that has 256 or more elements open around it, counting the parents it builds itself, and keeps its content. Trell removes an allowed element that has 128 or more kept elements open around it, keeping its content, because the reference's count can be up to twice Trell's. If the tree that Trell builds still has an element nested more than 256 deep, Trell returns nothing.
- Limits on misnested HTML. Trell checks the limits twice: on the tags it keeps, before it builds the tree, and on the tree. On the tree it counts each formatting element once for `elements`, as above, and it counts the formatting elements open around each element the way a browser nests them, so it refuses a page whose misnested tags leave more than the limit open even though no more than the limit are open in the source. Whatever the limits, Trell also refuses a page whose tree holds more than 100,000 elements.

In each case Trell keeps no element or attribute that the reference removes. If Trell cannot produce output whose every element and attribute is allowed, or whose HTML parses into itself, it returns nothing.

## Changing the policy

Change `app-html-policy.json`, add corpus cases that show the change, generate their `expected` output with the reference, and update every implementation that loads these files.

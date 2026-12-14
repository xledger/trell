# Apps

A host can show a worker's apps to signed-in people. For each page view and form post it calls the worker's `handleAppRequest` handler and shows the HTML the handler returns, after sanitizing it. One worker can hold several apps; the handler tells them apart by `context.request.app`.

## Contract

```ts
context.request: {
    method: "GET" | "POST",
    path: string,                    // the decoded path below the app's URL; "" for its root
    query: Record<string, string | string[]>, // an array for a parameter given more than once
    form: Record<string, string>,    // filled only for a POST, from its body
    app: string,                     // the app's name
    view: { id: string },            // the same for every request within one page view
}
context.viewer:
    | { kind: "user" }
    | { kind: "user", user_id: number, owner_id: number, owner_team_id: number, user_title?: string }

returns:
    | { status: 200 | 400..599, html: string }   // html at most 256 KiB in UTF-8
    | { redirect: string }                        // a path below the app's URL, sent as a 303
```

- The viewer is always a signed-in person. The ids appear only when the app's owner has turned on viewer identity: `user_id` is the person, `owner_id` the account they are signed in as, and `owner_team_id` the account that owns the app. Write code that works without them.
- `path` is decoded (`%20` and `+` become spaces) and keeps a trailing `/`. A path or query string with an escape that cannot be decoded, such as `%zz`, gets a 400 before the handler runs.
- Check `Array.isArray(request.query.x)` before using a parameter that a URL might repeat. `?flag` without `=` is not supported; use `?flag=1`.
- A POST body must be URL-encoded, at most 64 KiB. A repeated field keeps its last value, and a field with an undecodable escape is dropped. A form keeps at most 100 fields, with no promise which, and each value is cut to 8192 characters.
- `redirect: ""` reloads the current URL, query string included. Any other redirect path is segments of letters, digits, `.`, `_`, `~`, and `-` joined by `/`, with no `.` or `..` segment; it may not hold a query string, `%`, or a leading `/`. Redirect after a successful POST, so that a reload does not post again.
- Anything else counts as an invalid response and the person sees an error page. So does a handler that throws, times out, or does not exist. A result larger than 1 MiB is invalid too.
- `context.env` and `context.publicUrl` work as in every handler.

## What survives sanitizing

The host keeps only what this list names. Everything else is removed; a removed element keeps its text and children, except that `script`, `style`, `iframe`, and `title` go with everything inside them, and `noscript`, `noembed`, `noframes`, `object`, `frame`, and `frameset` lose their own text but keep any allowed elements inside them. Elements inside `svg` and `math` are treated like any other element that is not allowed. Write well-formed HTML: keep table rows and cells inside a `<table>`, options inside a `<select>`, and list items inside a list, because `trell dev` and a host may repair broken nesting differently. `Trell/Apps/Policy/README.md` in the Trell repository has the exact rules.

- Elements: `div span p h1`–`h6 strong em b i u br hr small blockquote pre code ul ol li dl dt dd table thead tbody tfoot tr td th caption form fieldset legend label button input select option optgroup textarea img`. A `<span>` or `<input>` with no attributes left is removed.
- `class` on any of them, when every class is a platform class: `app-heading app-subheading app-text app-text-muted app-card app-divider app-stack app-row app-table app-label app-help-text app-error app-input app-select app-textarea app-button app-button-primary app-button-secondary app-badge app-badge-success app-badge-error`. One unknown class removes the whole attribute.
- `id`, `for` on `label input select textarea button fieldset div span`, and `name` on `input select textarea button`: a letter, then up to 63 letters, digits, `_`, `.`, or `-`.
- `value` on `input button option`; `placeholder` on `input textarea`.
- `type` on `input`: `text number email tel date checkbox radio hidden submit search` (never `password` or `file`). `type` on `button`: `submit reset`. `method` on `form`: `get post`.
- `required disabled readonly multiple checked selected` on form elements, with any value. One written without a value, as in `<input checked>`, comes out as `checked="checked"`.
- `maxlength min max step rows cols size` on `input textarea select`, and `colspan rowspan` on `td th`: digits only.
- `img` with `src`, `alt`, `width`, `height` (digits), and `class`. `src` must be exactly a URL that `context.publicUrl(path)` returned for a `.png`, `.jpg`, `.jpeg`, `.gif`, `.webp`, `.avif`, `.ico`, or `.svg` file of at most 2 MB in `.trell/resources/public`. Otherwise the whole `<img>` goes. Keep the directory small: with more than 10,000 images in it, `trell dev` shows none, and a host may drop some.

A page may hold at most 10,000 elements, and at most 8 formatting elements (`b code em i small strong u`) open at once. Past either limit the person sees an error page and none of the HTML; `trell dev` shows which limit and what to change. Paginate long tables and lists with a query parameter and a GET form. Close every formatting element with its end tag inside the paragraph, list item, or cell it opened in: a browser reopens one that is still open when its block ends in everything after it.

There is no `href`, `action`, `formaction`, `target`, `style`, or event handler attribute. A form posts to the page it is on, and the handler decides what to show from `request.path`, `request.query`, and `request.form`. Navigate between pages with a GET form, or with a redirect after a POST.

The page has no scripts and runs in a sandbox. Its Content-Security-Policy allows images only from the worker's public resources.

## Local development

```sh
trell init --app                                   # worker.js with handleAppRequest, .trell/dev.toml, a sample logo
trell dev                                          # prints http://localhost:7070/apps/<token>/; apps are at <that>/<name>
trell dev --port 8080
trell run app --app hello                          # prints the sanitized HTML
trell run app --app hello --method POST --form name=Ada --query tab=2 --path orders/42
```

`trell dev` runs the handler for each request as a host would, with the same sanitizer, stylesheet, headers, form handling, and redirects, and serves `.trell/resources/public` at `/public/<token>/`. Every app and image URL holds a random token that the server prints at startup and changes on every run; requests without it get a 404. An app's root URL has no trailing slash. It logs a warning for every element and attribute the sanitizer removed, without attribute values; read those logs when something does not show up. It shows a handler's error on the page. It reads `worker.js`, `.env`, and `.trell/dev.toml` again on every request. Each run may take 5 seconds to load and 10 to run.

`trell run app` prints the sanitized HTML on stdout and logs on stderr. It exits with 0 for a valid response, including a redirect, which it logs and does not print, and 1 otherwise. Images get the URLs `trell dev` would serve them at; pass `--dev-token <token>` to fill in the token a running `trell dev` printed, or the URLs hold `TOKEN`.

`.trell/dev.toml`:

```toml
port = 7070                 # optional

[apps.hello]                # one table per app; trell dev's index page lists them
viewer_identity = true      # false (the default) gives context.viewer = { kind: "user" }
user_id = 1                 # the ids context.viewer carries when viewer_identity is true
owner_id = 1
owner_team_id = 1
user_title = "Local user"
```

An app missing from the file still works at its URL, without viewer identity.

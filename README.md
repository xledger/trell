# Trell

[![NuGet version (Trell)](https://img.shields.io/nuget/v/Trell.svg?style=flat-square)](https://www.nuget.org/packages/Trell/)

<img src="assets/images/Trell_Logo.png" title="Trell Logo" width="142" height="143" />

Trell is an observable and extensible execution engine that wraps V8.

# Installation

Make sure .NET is installed:

https://dotnet.microsoft.com/en-us/download

Then run this command:

```
dotnet tool install --global Trell
```

# Usage

Via `trell -h`:

```
USAGE:
    trell [OPTIONS] <COMMAND>

EXAMPLES:
    trell init
    trell serve
    trell run cron
    trell run upload example.csv
    trell run app --app hello

OPTIONS:
    -h, --help    Prints help information

COMMANDS:
    init                                    Initialize directory with a new worker to get started with trell faster
    serve                                   Start trell as a server, accepting commands via gRPC
    run <handler-fn>                        Run a handler on the worker
    dev                                     Serve the worker's apps on a local web server, as a host would
    run-file <file-name> <function-name>    Run a user-defined handler from a specified file
    install-skill                           Install the trell-worker skill, which teaches coding agents to write Trell workers
```

## Serving gRPC

`trell serve` accepts gRPC requests on the Unix socket named by `socket` in `Trell.toml`.
To accept them over TCP as well, set `listen` to a `host:port`:

```toml
socket = "server.sock"
listen = "127.0.0.1:3000"
```

The host is an IP address (IPv6 in brackets, as in `[::1]:3000`), `localhost`, or `*` for every
address. Without `listen`, the server opens no TCP port. The gRPC API has no authentication, so
anyone who can reach the address can run workers, query their databases, and delete them. Bind
it to an address that only trusted clients can reach.

### Worker pool

The server runs each user's work in one of `worker.pool.size` worker processes. It binds a user to
a process on the user's first request, and the user keeps that process while any of its requests
run. When every process is bound and a new user sends a request, the server gives the new user
the process of the user that has gone longest without a running request, provided that user has
been idle for at least `worker.pool.idle_timeout` (default `"30s"`). If no user qualifies, the
request fails with "Too much work." A negative timeout, such as `"-00:00:01"`, keeps each user on
its process for the life of the server.

If a worker process exits or crashes, requests that were running on it fail. The next request
that would use the process gets a newly started process instead, whichever user sends it.

```toml
[worker.pool]
size = 8
idle_timeout = "30s"
```

### Public resources

A worker can keep files for browsers to load directly, such as images, in `.trell/resources/public/` in its code directory. Trell does not serve these files itself. A host that serves them sets `publicResourcesUrl` on the work order's `Workload` to the URL prefix of the directory, for example `https://assets.example.com/<worker>/<version>/public/`.

The worker gets the URL of one file from `context.publicUrl(path)`, which returns the prefix followed by the path, with a `/` between them if the prefix does not end with one. The path is relative to `.trell/resources/public` and follows Trell's rules for code file names: letters, digits, `_`, `-`, `.`, and `/` only, no leading `/`, no `..` or `.` segments, no segment that starts or ends with `.`, and a case that matches the file on disk. The file and the directories that lead to it must not be symbolic links or junctions. `publicUrl` throws when the path breaks these rules, when the file does not exist, or when the work order has no `publicResourcesUrl`. `trell run cron`, `request`, and `upload` and `trell run-file` leave the field unset. `trell dev` and `trell run app` set it to the URL where `trell dev` serves the files; see [Apps](#apps).

Because the path can hold only those characters, a host that serves the directory can match a request against the worker's files exactly.

# Apps

A worker can serve small web apps: pages of HTML with forms, shown to a signed-in person by the host. One worker can hold several apps. The host calls the worker's `handleAppRequest` handler for every page view and form post, and passes the app's name in `context.request.app`.

```js
async function handleAppRequest(context) {
    const { request, viewer } = context;
    if (request.method === "POST") {
        // save request.form.title somewhere, then show the list again
        return { redirect: "" };
    }
    return {
        status: 200,
        html: `<h1 class="app-heading">Tasks</h1>
               <img src="${context.publicUrl("logo.png")}" alt="Logo" width="32" height="32">`,
    };
}

export default { handleAppRequest };
```

## What the handler receives

```ts
context.request: {
    method: "GET" | "POST",
    path: string,                    // the decoded path below the app's URL, "" for its root
    query: Record<string, string | string[]>, // an array for a parameter given more than once
    form: Record<string, string>,    // only for a POST, from its URL-encoded body
    app: string,                     // the app's name
    view: { id: string },            // the same for every request within one page view
}
context.viewer:
    | { kind: "user" }
    | { kind: "user", user_id: number, owner_id: number, owner_team_id: number, user_title?: string }
```

The viewer is always a signed-in person. The host passes the ids only for an app whose owner has asked for them: `user_id` is the person, `owner_id` is the account they are signed in as, and `owner_team_id` is the account that owns the app. `context.env` and `context.publicUrl` work as for every other handler.

`path` is decoded: `%20` and `+` become spaces, and `%C3%A9` becomes `é`. It keeps a trailing `/`, so `orders/` and `orders` are different paths. The host refuses a path or query string with an escape it cannot decode, such as `%zz`.

`query` holds each parameter once. A parameter given once has a string value; one given more than once, as in `?tag=a&tag=b`, has an array of its values in order. A parameter written without `=`, as in `?flag`, is not supported; write `?flag=1`.

The body of a POST may be at most 64 KiB and must be `application/x-www-form-urlencoded`. In `form`, a repeated field keeps its last value. A field whose name or value holds an escape that cannot be decoded is dropped. A form keeps at most 100 fields, and each value at most 8192 characters; the host drops the rest, and does not promise which fields it keeps.

## What the handler returns

- `{ status, html }` shows a page. `status` is 200 or an error status from 400 to 599. `html` is the body of the page, at most 256 KiB in UTF-8.
- `{ redirect: path }` sends the browser to `path` below the app's URL with a 303, so that a reload does not post the form again. `""` means the current URL, query string included. The path is made of segments of letters, digits, `.`, `_`, `~`, and `-` joined by `/`, with no `.` or `..` segment.

Anything else, including a result over 1 MiB, counts as an invalid response, and the person sees an error page. So do a handler that throws, one that runs past its time limit, a worker without `handleAppRequest`, and HTML that is over one of the limits below.

## What the host does with the HTML

The host sanitizes the HTML against an allowlist and keeps only what the allowlist names: basic text, list, table, and form elements; `id`, `for`, `name`, `value`, and a few other form attributes; and the class names that the platform stylesheet defines, such as `app-card`, `app-heading`, `app-button-primary`, and `app-table`. It removes scripts, styles, `style` attributes, links, form `action`s, and every other class. A form therefore always posts to the page it is on. The host inlines the platform stylesheet in the page and serves it in a sandbox with forms only, under a Content-Security-Policy that blocks scripts and every load except images from the worker's public resources.

An `<img>` keeps its `src` only when the `src` is exactly the URL `context.publicUrl(path)` returns for an image in `.trell/resources/public`. Apps may show PNG, JPEG (`.jpg` or `.jpeg`), GIF, WebP, AVIF, ICO, and SVG files of at most 2 MB. `<img>` may also have `alt`, `width`, `height`, and `class`. A host may stop listing a directory with very many images; `trell dev` shows no images at all when `.trell/resources/public` holds more than 10,000 of them or their paths add up to more than 262,144 characters.

A page may hold at most 10,000 elements, and at most 8 formatting elements (`<b>`, `<code>`, `<em>`, `<i>`, `<small>`, `<strong>`, `<u>`) may be open at once. The host shows an error page in place of a page that is over either limit. Show long lists a page at a time, and close each formatting element inside the paragraph, list item, or cell it opened in: a browser opens one that is still open when its block ends again in everything after it, so a few left open multiply the size of the whole page.

Write well-formed HTML. Keep table rows and cells inside a `<table>`, options inside a `<select>`, and list items inside a list: `trell dev` and a host can repair broken nesting in different ways, and `trell dev` removes a stray row, cell, or option with its content.

The policy, the platform stylesheet, and a corpus of test cases are in [`Trell/Apps/Policy`](Trell/Apps/Policy), in a format that any host can load. Its README describes the format and the rules for everything the policy does not name.

## Developing apps locally

`trell init --app` adds a starter app called `hello`: a `handleAppRequest` with a form, a `.trell/dev.toml`, and a sample image.

`trell dev [--port n]` serves every app of the worker in the current directory on `http://localhost:7070/`, or the port that `.trell/dev.toml` or `--port` names. At startup it prints an address such as `http://localhost:7070/apps/3f9c.../`, with a random token that changes on every run; every app URL and image URL needs it, so that other web pages open in the same browser cannot run the handler or probe for images. That address is an index page that lists the apps in `.trell/dev.toml`. An app is at `/apps/<token>/<name>`, for any name, and its sub-paths are below that. It runs `handleAppRequest` for each request the way a host would: it reads `.env` into `context.env`, decodes form posts, follows redirects, sanitizes the HTML, adds the platform stylesheet and the same headers, and serves `.trell/resources/public` at `/public/<token>/`. It logs every element and attribute that the sanitizer removed, without the attribute's value, and shows a handler's error on the page. It listens only on the loopback addresses for its port; it ignores `ASPNETCORE_URLS`, `appsettings.json`, and any other ASP.NET Core setting that names an address. It reads `worker.js`, `.env`, and `.trell/dev.toml` again for every request, so edits apply on reload. Each handler run may take 5 seconds to load and 10 seconds to run. In `trell dev`, `view.id` stays the same for an app until the server restarts.

`.trell/dev.toml` lists the apps and says, for each, whether its handler sees the viewer's ids:

```toml
port = 7070                 # optional

[apps.hello]
viewer_identity = true      # context.viewer gets the ids below; false (the default) gives { kind: "user" }
user_id = 1
owner_id = 1
owner_team_id = 1
user_title = "Local user"

[apps.reports]
viewer_identity = false
```

`trell run app --app <name>` runs `handleAppRequest` once and prints the sanitized HTML on stdout, with log lines on stderr. `--method POST`, `--form key=value` (repeatable), `--query key=value` (repeatable; repeat a key to give it several values), and `--path a/b` fill in the request. Image URLs point where `trell dev` serves the files; `--dev-token <token>` puts in the token that a running `trell dev` printed, and without it the URLs hold `TOKEN` instead. The command exits with 0 when the handler returns a valid response, including a redirect, which it logs and does not print, and with 1 otherwise.

```
trell run app --app hello
trell run app --app hello --method POST --form name=Ada
```


# Agent skill

Trell ships with a skill, `trell-worker`, that teaches coding agents such as Claude Code and Codex how to write Trell workers. It covers the handler contract, the runtime APIs and the places where they differ from Node and the browser, SQLite, and time limits.

To install it, run `trell install-skill` and choose one or more locations from the list. To install without prompts, name each location:

```
trell install-skill --target claude            # ~/.claude/skills, for all projects
trell install-skill --target claude-project    # ./.claude/skills, for this project
trell install-skill --target codex             # ~/.codex/skills
trell install-skill --target agents            # ~/.agents/skills
trell install-skill --target agents-project    # ./.agents/skills
trell install-skill --path path/to/skills      # any other skills directory
```

If the skill is already installed in a location, `install-skill` asks before overwriting it. `--force` overwrites without asking. Run `install-skill` again after upgrading Trell to get the skill for the new version.

The skill's source is in [`Trell/Skill/trell-worker`](Trell/Skill/trell-worker).

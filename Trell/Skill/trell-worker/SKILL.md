---
name: trell-worker
description: Write, run, and debug Trell workers. A worker is a JavaScript module (usually worker.js) that the Trell engine runs inside V8 through handlers such as onCronTrigger, onRequest, onUpload, and handleAppRequest, which serves web apps. Use this skill whenever the user works in a directory containing Trell.toml or a Trell worker.js, mentions `trell init`, `trell run`, `trell run-file`, or `trell dev`, writes or debugs an app, asks to add or change a worker handler, store data in a worker's SQLite database, call an HTTP API from a worker, or asks why a worker fails, times out, or returns the wrong result, even if they only say "the worker". Trell is neither Node nor a browser, and many familiar globals are missing, so read this before writing any worker code.
---

# Writing Trell workers

Trell runs JavaScript inside V8 (through Microsoft ClearScript) on behalf of a .NET host. A *worker* is an ES module whose default export is an object of handler functions. Trell imports the module, calls one handler, and returns the handler's result as JSON.

The most common mistake is to write Node or browser code. Trell has no `setInterval`, no `URL`, no `require`, no `process`, no npm packages, and no `crypto`. Check the "What the runtime provides" section below before you reach for a global.

## How Trell calls a worker

The entry file is `worker.js` in the worker's code directory. Its default export maps handler names to functions:

```js
async function onCronTrigger(context) {
    console.log(`cron fired at ${context.trigger.timestamp.toISOString()}`);
}

async function onRequest(context) {
    const body = JSON.parse(new TextDecoder().decode(context.request.body));
    return { received: body };
}

async function onUpload(context) {
    const text = await context.file.text();
    return { lines: text.split('\n').length };
}

export default { onCronTrigger, onRequest, onUpload };
```

Trell passes each handler a single `context` object. Trell builds it like this:

```js
{ ...data, <argument>: value, env, publicUrl }
```

- `data` is the JSON object from the work order's `data` field, spread at the top level. The local CLI sends `{ timestamp: "<unix seconds, as a string>" }`. A data key named `env`, `publicUrl`, or the same as the argument name is overwritten, so avoid those keys.
- `env` is the JSON object from the work order's `env` field: secrets and settings. `trell run` fills it from `.env`; `trell run-file` sends `{}`.
- `publicUrl(path)` returns the URL of a file in the worker's public resources directory. See "Public files" below.
- The argument depends on which handler Trell calls:

| Handler | Argument | Shape |
|---|---|---|
| `onCronTrigger` | `context.trigger` | `{ cron: string, timestamp: Date }` |
| `onRequest` | `context.request` | `{ url: string, method: string, headers: object, body: ArrayBuffer }` |
| `onUpload` | `context.file` | a `File` with `name`, `type`, `size`, `text()`, `arrayBuffer()`, `bytes()`, `slice()` |
| `handleAppRequest` | `context.request`, `context.viewer` | see "Apps" below |
| any other exported name | `context.argv` | `string[]` |

Handlers may be `async` or plain functions. Trell awaits a returned promise, passes the value through `JSON.stringify`, and sends the string back as the result message. A `Date` becomes an ISO string; returning nothing yields an empty message.

If a handler throws, or its promise rejects, the result code is `UserException`. The message is the error's `toString()` (for example `Error: boom`), and the JavaScript stack trace comes back in the result's `scriptError` field. Other result codes a worker can cause:

| Code | Cause |
|---|---|
| `Timeout` | The module took longer than the startup limit to load, or the handler ran past the execution limit. |
| `EntryPointNotDefined` | The default export has no function with the requested name. Check the spelling and that the function is in the `export default { ... }` object. |
| `UnauthorizedDatabaseAccess` | The worker opened a `shared/...` database that the work order did not grant. |
| `InvalidPath` | The entry file name breaks Trell's path rules (see "Modules and files"). |

## What the host decides

Trell runs one handler and returns its result. The program that sends the work order, the host, decides everything around that. Write workers with these facts in mind:

- **One code directory can serve many workers.** A work order names the code directory and the worker separately. A host can run the same code for several workers, and each worker gets its own databases, `env`, and `data`. Do not hard-code settings that differ between workers; read them from `context.env` or `data`. Do not assume a database already holds another worker's rows.
- **The host adds its own keys to `data`.** Because `data` is spread onto `context`, a host passes its own inputs this way, such as details about the trigger or the caller. Which keys exist, and what they mean, is up to the host; read its documentation. The table above lists only what Trell itself adds.
- **The host decides what a result means.** Trell hands back the JSON string and the result code. Whether `onRequest`'s return value becomes an HTTP response, and in what shape, is up to the host. A host may also count failures: repeated `UserException` or `Timeout` results can lead it to stop sending work for that trigger, so fail only when the work really failed.
- **The host chooses the time limits per handler** (see "Time limits").

## Develop and test locally

Install the CLI with `dotnet tool install --global Trell`. Then, in an empty directory:

```sh
trell init                                   # writes Trell.toml, worker.js, .env, .gitignore, data/
trell run cron                               # calls onCronTrigger
trell run request payload.json               # calls onRequest; the file becomes the body
trell run request payload.json --url https://example.com/hook -H "X-Token: abc"
trell run upload report.csv                  # calls onUpload with the file
trell run-file jobs.js rebuild_index a b     # calls rebuild_index in jobs.js with argv ["a", "b"]
```

Run these from the directory that holds `Trell.toml`. Each command runs the handler once, in-process, and logs a line like:

```
Run: Execution Id: id-1 Result: { "code": "Success", "message": "{\"lines\":3}" }
```

The process exits with code 0 only when the result code is `Success`. When the handler throws, times out, or does not exist, or when the command line is wrong, it exits with 1, so scripts and CI can check the exit code. Lines logged by the worker appear above the `Result:` line as `Execution id-1 : <message>`.

`trell run request` always sends a `POST`, uses `http://www.example.com/fetch` as the URL unless you pass `--url`, and sets `Content-Type` to the file's MIME type, such as `application/json`. A `Content-Type` passed with `-H` replaces it.

`.env` uses TOML syntax, not dotenv syntax. Write `API_KEY = "abc"`, with the value quoted. The handler reads it as `context.env.API_KEY`.

To try a time limit locally, add a section to `Trell.toml`:

```toml
[worker.limits]
max_startup_duration = "1s"
max_execution_duration = "30s"
grace_period = "5s"
```

## What the runtime provides

Available as globals:

- `fetch(url, options)` and `Headers`: HTTP requests. Request bodies must be strings. Redirects are not followed.
- `setTimeout(callback, delay, ...args)` and `clearTimeout(id)`. A timer fires only while the handler is still running; see "Time limits".
- `console.log`, `console.warn`, `console.error`, and `console.status(text, { appearance })`.
- `TextEncoder` and `TextDecoder` (UTF-8 only), `Blob`, and `File`.
- `DOMParser` and `XMLSerializer`, from a bundled copy of `@xmldom/xmldom`, for XML.
- `sqlite.open(...)`: per-worker SQLite databases.
- Everything built into the JavaScript language itself: `JSON`, `Promise`, `Date`, `Map`, `Intl`, typed arrays, `BigInt`, and so on.

`Headers`, `Blob`, `File`, `TextEncoder`, `TextDecoder`, `DOMParser`, and `XMLSerializer` are top-level declarations, not properties of `globalThis`. Refer to them by bare name; `globalThis.Blob` is `undefined`.

Missing, with what to do instead:

| Missing | Instead |
|---|---|
| `setInterval`, `queueMicrotask` | Repeat with a loop that awaits a `setTimeout` promise, and queue a microtask with `Promise.resolve().then(fn)`. For work that repeats across runs, let the host send cron triggers. |
| `URL`, `URLSearchParams` | Build and parse URLs with string functions and `encodeURIComponent`. |
| `atob`, `btoa` | Write a small base64 helper over `Uint8Array`. |
| `crypto`, `structuredClone` | No hashing or random UUIDs. Use `JSON.parse(JSON.stringify(x))` to deep-copy plain data. |
| `Response`, `Request`, `FormData`, `AbortController` | Use the object `fetch` returns, and send form data as a URL-encoded or JSON string. |
| `require`, `process`, Node built-ins, npm packages | Use ES `import` of `.js` files inside the worker's directory. Configuration arrives in `context.env`. |

Read `references/runtime-api.md` for the exact behavior of `fetch`, `console`, `Blob`/`File`, text encoding, XML, and SQLite. It lists several sharp edges that differ from the web standards; read it before you write code that uses those APIs.

## Storing data with SQLite

Each worker has its own directory of SQLite databases. Open one, run SQL, and close it:

```js
const db = await sqlite.open();                     // the "default" database
await db.exec({ sql: 'CREATE TABLE IF NOT EXISTS seen (id TEXT PRIMARY KEY, at TEXT)' });
await db.exec({
    sql: 'INSERT OR IGNORE INTO seen (id, at) VALUES ($id, $at)',
    parameters: { $id: 'a1', $at: new Date().toISOString() },
});
const rows = (await db.query({ sql: 'SELECT * FROM seen' })) ?? [];
db.close();
```

Three facts cause most SQLite bugs in workers:

1. `query` returns `null`, not `[]`, when no rows match. Write `(await db.query(...)) ?? []`.
2. Every integer and real column comes back as a **string**, so 64-bit values survive `JSON.parse`. Convert with `Number(row.n)` or `BigInt(row.n)` before arithmetic; `row.n + 1` concatenates.
3. Always pass values through `parameters`. Never build SQL by string concatenation.

Database names may contain only lowercase letters, digits, and `_`. Each database is capped in size (1024 pages, 4 MiB at the default page size, unless the host configures otherwise), and writes fail with a "database or disk is full" error past the cap. `ATTACH` is refused, and only an allowlist of `PRAGMA`s runs (`cache_size`, for one, is refused).

The databases are not private to the worker code. Through Trell's API, the host can query a worker's databases, for example to show their contents to the worker's owner, and can delete the worker together with its databases. Do not treat them as a place to hide secrets from the host.

A worker can also open shared databases named `shared/<name>`, which belong to the user rather than the worker. The work order must list each one; `trell run` grants every `data/shared/*.db` file. Transactions, `queryOne`, and the full API are in `references/runtime-api.md`.

## Public files

Put files that a browser should load straight from the host, such as images, in `.trell/resources/public/` in the worker's code directory. When the host serves that directory, it sends its URL prefix in the work order, and `context.publicUrl(path)` returns the URL of one file:

```js
// .trell/resources/public/img/logo.png
const src = context.publicUrl('img/logo.png');   // "<prefix>img/logo.png"
return `<img src="${src}" alt="Logo">`;
```

- The path is relative to `.trell/resources/public` and follows the rules for file names in "Modules and files": letters, digits, `_`, `-`, `.`, and `/` only, no leading `/`, no `..` or `.` segments, no segment that starts or ends with `.`, and the case must match the file on disk. A path with a space, `\`, `?`, `#`, or `%` is refused.
- The file, `.trell/resources/public`, and every directory on the way must be plain files and directories, not symbolic links or junctions; `publicUrl` throws for a link.
- `publicUrl` checks that the file exists. It throws an `Error` starting with `context.publicUrl:` when the path breaks a rule, when the file is missing, or when the work order has no prefix, and a `TypeError` when the path is not a string.
- `trell run cron`, `request`, and `upload` and `trell run-file` send no prefix, so `publicUrl` throws there. Catch the error if a handler should still run locally. `trell dev` and `trell run app` send the prefix where `trell dev` serves the files.
- The host decides whether to serve the files and which file types and sizes it accepts. Anyone with a URL can fetch the file, so put nothing secret there.

## Apps

A worker can serve small web apps: HTML pages with forms that a host shows to a signed-in person. The host calls `handleAppRequest` for each page view and form post; one worker can hold several apps, told apart by `context.request.app`. The handler gets `context.request` (`method`, `path`, `query`, `form`, `app`, `view.id`) and `context.viewer`, and returns `{ status, html }` or `{ redirect: path }`:

```js
async function handleAppRequest(context) {
    const { request } = context;
    if (request.method === 'POST') {
        // save request.form.title, then show the page again without re-posting on reload
        return { redirect: '' };
    }
    return { status: 200, html: `<h1 class="app-heading">Hello from ${escapeHtml(request.app)}</h1>` };
}
```

- The host sanitizes `html`: no scripts, styles, `style` attributes, links, or form `action`s, and only the platform's `app-*` classes. Escape every value you put into the HTML with your own helper; the runtime has none.
- A page may hold at most 10,000 elements and have at most 8 formatting elements such as `<b>` open at once; past either, the person sees an error page. Paginate long lists, and close every formatting element.
- An `<img>` survives only when its `src` is exactly what `context.publicUrl(path)` returns for a PNG, JPEG, GIF, WebP, AVIF, ICO, or SVG file of at most 2 MB in `.trell/resources/public`.
- Develop with `trell init --app`, `trell dev` (prints an address with a per-run token, serves every app at `http://localhost:7070/apps/<token>/<name>`, and logs what the sanitizer removed), and `trell run app --app <name> [--method POST --form k=v]`, which prints the sanitized HTML.

Read `references/apps.md` for the full contract, the allowed elements, attributes, and classes, and `.trell/dev.toml`, before you write an app.

## Time limits

The host sets three limits, and a work order can only shorten them:

- **Startup**: how long importing `worker.js` and its imports may take. Keep top-level code cheap; do work inside handlers.
- **Execution**: how long the handler may run.
- **Grace period**: extra time after both limits before Trell gives up on the execution entirely.

Hosts usually set different limits for different handlers. Handlers that answer a waiting caller, such as `onRequest` and `handleAppRequest`, often get only a few seconds, while scheduled work such as `onCronTrigger` may get minutes. Keep request and app handlers short, and move slow work to a scheduled handler that records its progress in SQLite. The limits `trell run` uses come from `Trell.toml`, not from any host, so a handler that finishes locally can still time out on a host.

When a limit passes, Trell interrupts the script, even a synchronous `while (true) {}` or a pending `fetch`, and the result code is `Timeout`. After that, `console` and `sqlite` calls throw instead of running.

Timers belong to the execution that set them. When the handler returns or times out, Trell cancels every pending timer, and its callback never runs, not even in a later execution. To wait, await the timer before returning:

```js
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
await sleep(500);   // counts against the execution limit
``` For long jobs, process data in batches and record progress in SQLite, so that the next run can continue where a timed-out run stopped.

## Modules and files

- Use ES module syntax: `import` and `export`. CommonJS `require` does not exist.
- Import other files by relative path with the `.js` extension: `import { parse } from './lib/parse.js'`. The loader does not try other extensions, does not resolve bare package names, and refuses any file outside the worker's code directory.
- Separate directories in import paths with `/`. The loader refuses a path with `\`, such as `'.\\lib\\parse.js'`, on every OS.
- **File names are case-sensitive on every OS.** An import or entry file name must match the file on disk letter for letter, even on Windows and macOS. Importing `./utils.js` when the file is `Utils.js` fails with `"./utils.js" not found; the file on disk is "Utils.js"`.
- To use a third-party library, copy a self-contained ES module build of it into the worker's directory and import it by relative path. It must not depend on Node or browser globals from the "Missing" table.
- Name entry files (`worker.js`, or the file given to `trell run-file`) with letters, digits, `_`, `-`, and `.` only. Trell rejects spaces, `..`, and names that start or end with `.`, such as `.worker.js`.
- Each execution gets a fresh V8 engine. Module-level variables do not survive between runs; persist state in SQLite.

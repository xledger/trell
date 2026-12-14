using Microsoft.ClearScript;
using Microsoft.ClearScript.JavaScript;
using Microsoft.ClearScript.V8;
using Serilog;
using Trell.Engine.Extensibility;
using Trell.Engine.Extensibility.Interfaces;
using Trell.Engine.RuntimeApis;
using Trell.Engine.Utility.Concurrent;
using Trell.Engine.Utility.IO;

namespace Trell.Engine.ClearScriptWrappers;

public class EngineWrapper : IDisposable {
    public sealed record Work(
        RuntimeLimits Limits,
        string JsonEnv,
        AbsolutePath SourceDirectory,
        string Name
    ) {
        public sealed record RawArg(string Name, IScriptObject Object);

        public required RawArg Arg { get; init; }

        public TrellPath WorkerJs { get; init; } = TrellPath.WorkerJs;

        public string JsonUserData { get; init; } = "{}";

        /// <summary>
        /// The URL prefix that <c>context.publicUrl</c> puts before a public resource path, or
        /// null when the host does not serve the worker's public resources.
        /// </summary>
        public string? PublicResourcesUrl { get; init; }
    }

    readonly V8ScriptEngine engine;
    readonly Atom<TrellExecutionContext> currentContext = new();
    readonly SetOnceFlag isDisposed = new();
    readonly ITrellLogger log;
    readonly RuntimeLimits limits;

    internal EngineWrapper(
        V8ScriptEngine engine,
        TrellExtensionContainer extensionContainer,
        IReadOnlyList<IPlugin> extraPlugins,
        RuntimeLimits limits
    ) {
        this.engine = engine;

        log = extensionContainer.Logger;
        this.limits = limits;
        Log.Debug("Engine runtime limits: {Limits}", limits);

        static void AddPlugin(
            IAtomRead<TrellExecutionContext> ctx,
            EngineWrapper engine,
            IPlugin plugin
        ) {
            var instance = plugin.DotNetObject.Constructor(ctx, engine);
            var name = plugin.DotNetObject.AddToEngineWithName;
            engine.engine.AddHostObject(name, instance);
            engine.engine.Execute(plugin.JsScript);
        }

        AddPlugin(currentContext, this, new BrowserApi(extensionContainer.Logger));

        foreach (var plugin in extensionContainer.Plugins.Concat(extraPlugins)) {
            AddPlugin(currentContext, this, plugin);
        }
    }

    internal EngineWrapper(
        V8ScriptEngine engine,
        TrellExtensionContainer extensionContainer,
        RuntimeLimits limits
    )
        : this(engine, extensionContainer, [], limits) { }

    void EnableSourceLoading(AbsolutePath path) {
        Log.Debug("Source loading enabled from {Path}", path);

        engine.DocumentSettings.AccessFlags |= DocumentAccessFlags.EnableFileLoading;
        engine.DocumentSettings.SearchPath = path;
        engine.DocumentSettings.FileNameExtensions = ".js";
        engine.DocumentSettings.Loader = new TrellDocumentLoader();
    }

    public class TrellDocumentLoader : DocumentLoader {
        /// <summary>
        /// Concatenates `dir` and `file` and ensures that absolute path exists underneath `root`.
        /// </summary>
        public static bool TryGetRootedPath(string root, string dir, string file, out string path) {
            if (!Path.EndsInDirectorySeparator(root)) {
                root += Path.DirectorySeparatorChar;
            }
            root = Path.GetFullPath(root);

            if (!Path.EndsInDirectorySeparator(dir)) {
                dir += Path.DirectorySeparatorChar;
            }
            dir = Path.GetFullPath(dir);

            path = Path.GetFullPath(Path.Combine(dir, file));

            return path.StartsWith(root);
        }

        public override async Task<Document> LoadDocumentAsync(
            DocumentSettings settings,
            DocumentInfo? sourceInfo,
            string specifier,
            DocumentCategory category,
            DocumentContextCallback contextCallback
        ) {
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNullOrEmpty(specifier);
            if (!settings.AccessFlags.HasFlag(DocumentAccessFlags.EnableFileLoading)) {
                throw new UnauthorizedAccessException(
                    "File loading must be enabled on the script engine."
                );
            }

            var root = settings.SearchPath;

            var dir = settings.SearchPath;
            if (sourceInfo is DocumentInfo docInfo && docInfo.Uri is Uri docUri) {
                dir = Path.GetDirectoryName(docUri.AbsolutePath) ?? "";
                // Relocate the parent's including directory underneath the
                // root directory search path (the worker's src).
                dir = Path.Join(root, dir);
            }

            var extensions = settings.FileNameExtensions.Split(";");

            // Windows reads '\' as a separator but Linux reads it as part of a file name, so a
            // specifier such as "Lib\Helper.js" would load on one OS and not the other. Worker
            // file names already have to use '/', and module specifiers follow the same rule.
            if (specifier.Contains('\\')) {
                throw new FileNotFoundException(
                    $"\"{specifier}\" not found; module paths must use '/' as the separator",
                    specifier
                );
            }

            if (!TryGetRootedPath(root, dir, specifier, out var path)) {
                throw new FileNotFoundException(null, specifier);
            }

            // Code names must match the files on disk exactly, so that a worker that runs on a
            // case-insensitive file system also runs on a case-sensitive one.
            if (CodeFileCase.TryFindCaseMismatch(root, path, out var pathOnDisk)) {
                throw new FileNotFoundException(
                    $"\"{specifier}\" not found; the file on disk is \"{pathOnDisk}\"",
                    specifier
                );
            }

            if (File.Exists(path) && extensions.Contains(Path.GetExtension(path))) {
                // The paths we give to ClearScript appear to be at / so that
                // we can hide the actual path from the user.
                var pathUnderRoot = path.Substring(root.Length);
                var uri = new Uri("file://" + pathUnderRoot, UriKind.Absolute);
                var info = new DocumentInfo(uri) {
                    Category = category,
                    ContextCallback = contextCallback,
                };
                if (settings.LoadCallback is not null) {
                    settings.LoadCallback(ref info);
                }
                Log.Verbose("Loading script {Path}", path);
                var contents = await File.ReadAllTextAsync(path);
                var doc = new StringDocument(info, contents);
                return doc;
            }

            throw new FileNotFoundException(null, specifier);
        }
    }

    static async Task<object?> ResolveAsync(object? result) {
        if (result is Task<object> resultTask) {
            result = await resultTask;
        } else if (result is Task voidTask) {
            await voidTask;
            result = null;
        }
        return result;
    }

    internal void LoadJsLibrary(string fullFilePath, DocumentCategory category) {
        if (!File.Exists(fullFilePath) || Path.GetExtension(fullFilePath) != ".js") {
            throw new ArgumentException(
                "File path supplied to LoadJsLibrary must be for an existing JavaScript file"
            );
        }
        var folder = Path.GetDirectoryName(fullFilePath);
        var file = Path.GetFileNameWithoutExtension(fullFilePath);

        engine.DocumentSettings.SearchPath = Path.GetFullPath(folder!);
        engine.DocumentSettings.AccessFlags = DocumentAccessFlags.EnableFileLoading;

        engine.Execute(
            new DocumentInfo { Category = category },
            category == ModuleCategory.Standard
                ? $"import * as _tmp from '{file}';"
                : $"_tmp = require('{file}');"
        );
        var imported = engine.Evaluate("_tmp") as IScriptObject;
        if (!imported!.PropertyNames.Any()) {
            return;
        }
        var importedKeys = imported!.PropertyNames.Aggregate((x, y) => $"{x}, {y}");
        engine.Execute($"const {{ {importedKeys} }} = _tmp; _tmp = undefined;");
    }

    // There's something weird with ClearScript.  We should be able to pass
    // an IPropertyBag into the engine and have it be treated as a JS object.
    // But when we pass it in via IJavaScriptObject::InvokeAsFunction(), we get
    // `null` in place of the object within the engine.  So this ugly solution
    // is temporary, until we can figure out why IPropertyBags are getting mapped
    // to `null`.  Oddly, the objects map correctly if inside something else.  For
    // example the ContextWrapper has an IPropertyBag that's (as should be) accessible
    // from within the engine.
    internal IScriptObject CreateScriptObject(IDictionary<string, object> dict) {
        var obj = (IScriptObject)engine.Evaluate("({})");
        foreach (var item in dict) {
            obj.SetProperty(item.Key, item.Value);
        }
        return obj;
    }

    internal IScriptObject CreateJsStringArray(IList<string>? list) {
        var arr = (IScriptObject)engine.Evaluate($"Array({list?.Count ?? 0})");
        if (list is not null) {
            for (int i = 0; i < list.Count; i++) {
                arr[i] = list[i];
            }
        }
        return arr;
    }

    public IArrayBuffer CreateJsBuffer(ReadOnlySpan<byte> contents) {
        var buf = (IArrayBuffer)
            ((ScriptObject)engine.Evaluate("ArrayBuffer")).Invoke(true, [contents.Length]);
        if (contents.Length > 0) {
            buf.WriteBytes(contents, 0, (ulong)contents.Length, 0);
        }
        return buf;
    }

    public ScriptObject CreateJsFile(string filename, string type, ReadOnlySpan<byte> contents) {
        return (ScriptObject)
            ((ScriptObject)engine.Evaluate("File")).Invoke(
                true,
                [new object[] { CreateJsBuffer(contents) }, filename, new { type },]
            );
    }

    public async Task<object?> RunWorkAsync(TrellExecutionContext ctx, Work work) {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ctx.CancellationToken);
        // The runtime APIs see this token. It is also canceled when the execution ends, which
        // drops pending timers. Canceling it does not interrupt the engine; canceling `linked` does.
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
        ctx = ctx.WithCancellationToken(ended.Token);
        currentContext.Reset(ctx);
        try {
            EnableSourceLoading(work.SourceDirectory);
            var limits = this.limits.RestrictBy(work.Limits);

            object module;

            using (var t = Cancel(engine, linked, currentContext).After(limits.MaxStartupDuration)) {
                var workerFileName = work.WorkerJs.ToString();
                var loadWorkerJs = $"import('{workerFileName}')";
                var loadEvaluation = engine.Evaluate(workerFileName, false, loadWorkerJs);

                // A promise that waits on a canceled timer never settles, so stop waiting for
                // the script once the execution is canceled. The handler's result below too.
                module = loadEvaluation is Task<object> loadTask
                    ? await loadTask.WaitAsync(linked.Token)
                    : loadEvaluation;

                Log.Information("Evaluated `{Js}` to {M}", loadWorkerJs, module);

                if (module is Task<object> moduleResultTask) {
                    throw new TrellUserException(
                        new TrellError(
                            TrellErrorCode.TIMEOUT,
                            $"{workerFileName} took longer than {limits.MaxStartupDuration} to load"
                        )
                    );
                }
            }

            if (!(module is IJavaScriptObject worker
                && worker["default"] is IJavaScriptObject export
                && export[work.Name] is IJavaScriptObject fn
                && fn.Kind == JavaScriptObjectKind.Function
            )) {
                throw new TrellUserException(
                    new TrellError(
                        TrellErrorCode.ENTRY_POINT_NOT_DEFINED,
                        $"{work.WorkerJs} does not export function `{work.Name}`"
                    )
                );
            }

            using (var t = Cancel(engine, linked, currentContext).After(limits.MaxExecutionDuration)) {
                var result = await Task.Run(() => ((IScriptObject)
                    engine.Evaluate($$"""
                        ((hookFn, arg, env, data, publicResources) => hookFn({
                            ...JSON.parse(data),
                            {{work.Arg.Name}}: arg,
                            env: JSON.parse(env),
                            publicUrl(path) {
                                if (typeof path !== "string") {
                                    throw new TypeError("context.publicUrl: path must be a string");
                                }
                                const resolved = publicResources.Resolve(path);
                                if (resolved.Error !== null) {
                                    throw new Error(`context.publicUrl: ${resolved.Error}`);
                                }
                                return resolved.Url;
                            },
                        }))
                        """)).InvokeAsFunction(
                            fn,
                            work.Arg.Object,
                            work.JsonEnv,
                            work.JsonUserData,
                            new PublicResources(work.PublicResourcesUrl, work.SourceDirectory)
                        )
                );
                if (result is ScriptObject so
                    && so.GetProperty("then")
                        is IJavaScriptObject then
                            and { Kind: JavaScriptObjectKind.Function }
                ) {
                    var tcs = new TaskCompletionSource<object?>();
                    so.InvokeMethod(
                        "then",
                        (object v) => {
                            tcs.SetResult(v);
                        }
                    );
                    if (so.GetProperty("catch")
                        is IJavaScriptObject ctch
                            and { Kind: JavaScriptObjectKind.Function }
                    ) {
                        so.InvokeMethod(
                            "catch",
                            (object err) => {
                                tcs.SetException(new ScriptEngineException(err.ToString()));
                            }
                        );
                    }
                    result = await tcs.Task.WaitAsync(linked.Token);
                } else if (result is Task<object?> resultTask) {
                    result = await resultTask.WaitAsync(linked.Token);
                }

                result = ((ScriptObject)engine.Evaluate("JSON")).InvokeMethod("stringify", result);
                Log.Debug("Resolved `{Name}(...)` to {R}", work.Name, result);
                return await ResolveAsync(result);
            }
        } finally {
            ended.Cancel();
            currentContext.Reset(null);
        }
    }

    protected virtual void Dispose(bool disposing) {
        if (isDisposed.TrySet()) {
            engine.Dispose();
        }
    }

    ~EngineWrapper() {
        // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        Dispose(disposing: false);
    }

    public void Dispose() {
        // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    static CancelWrapper Cancel(
        V8ScriptEngine engine,
        CancellationTokenSource source,
        IAtomRead<TrellExecutionContext> ctx
    ) => new(engine, source, ctx);

    readonly struct CancelWrapper {
        readonly V8ScriptEngine engine;
        readonly CancellationTokenSource source;
        readonly IAtomRead<TrellExecutionContext> context;

        public CancelWrapper(
            V8ScriptEngine engine,
            CancellationTokenSource source,
            IAtomRead<TrellExecutionContext> context
        ) {
            this.engine = engine;
            this.source = source;
            this.context = context;
            source.Token.Register(Interrupt);
        }

        void Interrupt(object? start) {
            Log.Warning(
                "Execution {Id} for {User} interrupted.",
                context.Value?.Id,
                context.Value?.User.Id
            );
            try {
                // Interrupt deals with synchronous engine execution.
                engine.Interrupt();
                // Cancel deals with asynchronous execution in C# APIs.
                source.Cancel();
            } catch (ObjectDisposedException) {
                // The execution ended, and disposed the source or the engine, while this ran.
                // This happens when canceling the source lets RunWorkAsync finish.
            }
        }

        void Interrupt() {
            Interrupt(null);
        }

        public Timer After(TimeSpan timeout) {
            if (source.IsCancellationRequested) {
                engine.Interrupt();
                source.Token.ThrowIfCancellationRequested();
            }
            var timer = new Timer(Interrupt);
            // After the timeout, keep interrupting every 25 milliseconds until this timer is stopped.
            // No, seriously, engine, you need to stop running this code.
            timer.Change(timeout, TimeSpan.FromMilliseconds(25));
            return timer;
        }
    }
}

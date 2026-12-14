using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Trell.Engine.Extensibility;
using Trell.Rpc;

namespace Trell.IPC.Server;

public class TrellServer : Rpc.TrellServer.TrellServerBase {
    TrellConfig Config { get; }
    readonly TrellExtensionContainer extensionContainer;

    readonly WorkerPool pool;

    public TrellServer(TrellConfig config, TrellExtensionContainer extensionContainer) {
        Config = config;
        this.extensionContainer = extensionContainer;
        pool = new WorkerPool(config, extensionContainer);
    }

    public override async Task<WorkResult> Execute(
        ServerWorkOrder request,
        ServerCallContext context
    ) {
        using var lease = pool.AcquireWorkerHandle(request.WorkOrder.User.UserId);
        var worker = await lease.Value.GetClientAsync();
        return await worker.ExecuteAsync(request.WorkOrder);
    }

    public override async Task<QueryWorkerDbResult> QueryWorkerDb(
        QueryWorkerDbRequest request,
        ServerCallContext context
    ) {
        using var lease = pool.AcquireWorkerHandle(request.User.UserId);
        var worker = await lease.Value.GetClientAsync();
        return await worker.QueryWorkerDbAsync(request);
    }

    public override Task<EchoResult> Echo(EchoRequest request, ServerCallContext context) {
        var messages = request.Messages.Reverse().Select(m => string.Join("", m.Reverse()));
        var result = new EchoResult { Messages = { messages } };
        return Task.FromResult(result);
    }

    public override async Task<ListCurrentExecutionsResult> ListCurrentExecutions(
        Empty request,
        ServerCallContext context
    ) {
        var listTasks = pool.Handles
            .Select(async handle => {
                try {
                    if (handle.IsAvailable) {
                        var worker = await handle.GetClientAsync();
                        return await worker.ListCurrentExecutionsAsync(request);
                    } else {
                        return new ListCurrentExecutionsResult();
                    }
                } catch (Exception) {
                    // When some exceptions happen in the call to the worker,
                    // don't want to propagate that out of this call. Assume
                    // that the worker is not executing any jobs or has shutdown.
                    return null;
                }
            })
            .ToList();
        var workerResults = await Task.WhenAll(listTasks);

        var results = new ListCurrentExecutionsResult();
        foreach (var workerResult in workerResults) {
            if (workerResult is null) {
                continue;
            }

            foreach (var (userId, execs) in workerResult.ExecutionsByUserId) {
                if (!results.ExecutionsByUserId.TryGetValue(userId, out var descriptors)) {
                    results.ExecutionsByUserId[userId] = descriptors = new();
                }

                descriptors.Descriptors.AddRange(execs.Descriptors);
            }
        }
        return results;
    }

    public override async Task<DeleteWorkerAndCancelExecutionsResult> DeleteWorkerAndCancelExecutions(
        DeleteWorkerAndCancelExecutionsRequest request,
        ServerCallContext context
    ) {
        var r = new DeleteWorkerAndCancelExecutionsResult();
        var cancelExecutionsRequest = new CancelWorkerExecutionsRequest() { WorkerId = request.WorkerId };

        foreach (var handle in pool.Handles) {
            try {
                if (handle.IsAvailable) {
                    var worker = await handle.GetClientAsync();
                    foreach (var executionId in (
                        await worker.CancelWorkerExecutionsAsync(cancelExecutionsRequest)
                    ).CancelledExecutionIds
                    ) {
                        r.CancelledExecutionIds.Add(executionId);
                    }
                }
            } catch (Exception) {
                // copied pattern from above (ListCurrentExecutions), if an exception occurs
                // assume the worker isn't executing anything
            }
        }

        if (!extensionContainer.Storage!.TryResolveTrellPath(
            $"users/{request.User.UserId}/workers/{request.WorkerId}",
            out var dir,
            out var error
        )) {
            throw new TrellUserException(error);
        }

        DeleteWorkerDirectory(dir.ToString());

        return r;
    }

    /// <summary>
    /// Deletes a worker's directory and everything in it. A link inside it (a symbolic link or
    /// a junction) is deleted as a link: the walk never enters it, and nothing it points to is
    /// changed or deleted. If <paramref name="dir"/> is itself a link, only the link is deleted.
    /// ReadOnly is cleared only on real files and directories inside the tree, so they can be
    /// deleted on Windows.
    /// </summary>
    internal static void DeleteWorkerDirectory(string dir) {
        var root = new DirectoryInfo(dir);
        if (IsLink(root)) {
            DeleteLink(root);
        } else if (root.Exists) {
            DeleteTree(root);
        }
    }

    static readonly EnumerationOptions DeleteEnumeration = new() {
        // The defaults skip hidden and system entries, which must be deleted too.
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        MatchType = MatchType.Simple,
        RecurseSubdirectories = false,
    };

    static bool IsLink(FileSystemInfo entry) =>
        entry.Attributes != (FileAttributes)(-1)
        && (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || entry.LinkTarget is not null);

    static void DeleteTree(DirectoryInfo dir) {
        foreach (var entry in dir.EnumerateFileSystemInfos("*", DeleteEnumeration)) {
            if (IsLink(entry)) {
                DeleteLink(entry);
            } else if (entry is DirectoryInfo sub) {
                DeleteTree(sub);
            } else {
                ClearReadOnly(entry);
                entry.Delete();
            }
        }
        ClearReadOnly(dir);
        dir.Delete(recursive: false);
    }

    static void ClearReadOnly(FileSystemInfo entry) {
        if (entry.Attributes.HasFlag(FileAttributes.ReadOnly)) {
            entry.Attributes &= ~FileAttributes.ReadOnly;
        }
    }

    // Removes the link entry itself. On Windows a directory link (symbolic link or junction)
    // is removed with RemoveDirectory, which does not follow it; on Unix unlink removes any
    // symbolic link without following it.
    static void DeleteLink(FileSystemInfo link) {
        if (OperatingSystem.IsWindows() && link.Attributes.HasFlag(FileAttributes.Directory)) {
            Directory.Delete(link.FullName, recursive: false);
        } else {
            File.Delete(link.FullName);
        }
    }

    public override Task<Empty> NotifyWorkerReady(WorkerReady request, ServerCallContext context) {
        if (!pool.TrySetWorkerReady(request.WorkerId)) {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "WorkerId not found."));
        }
        Serilog.Log.Information("Worker {Id} is ready.", request.WorkerId);
        return Task.FromResult(MessageConstants.Empty);
    }

    /// <summary>
    /// Called from the worker (on a user's behalf) to log.
    /// </summary>
    /// <param name="request"></param>
    /// <param name="context"></param>
    /// <returns></returns>
    /// <exception cref="RpcException"></exception>
    public override Task<Empty> Log(LogRequest request, ServerCallContext context) {
        throw new NotImplementedException();

        //if (extensionContainer.Logger is not ITrellLogger logger) {
        //    return Task.FromResult(MessageConstants.Empty);
        //}

        //var trellLogLevel = request.LogLevel switch {
        //    LogLevel.Error => TrellLogLevel.Error,
        //    LogLevel.Warning => TrellLogLevel.Warn,
        //    _ => TrellLogLevel.Info,
        //};

        //if (!executionContextById.TryGetValue(request.ExecutionId, out var ctx)) {
        //    var metadata = new Metadata {
        //        { "ExecutionId", request.ExecutionId }
        //    };
        //    throw new RpcException(
        //        new Status(StatusCode.InvalidArgument, "ExecutionId does not exist"),
        //        metadata);
        //}

        //logger.Log(ctx, trellLogLevel, request.Message);

        //return Task.FromResult(MessageConstants.Empty);
    }
}

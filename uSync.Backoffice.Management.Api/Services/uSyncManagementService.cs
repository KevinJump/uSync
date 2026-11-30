using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Services;
using Umbraco.Extensions;

using uSync.Backoffice.Management.Api.Extensions;
using uSync.Backoffice.Management.Api.Models;
using uSync.BackOffice;
using uSync.BackOffice.Configuration;
using uSync.BackOffice.Hubs;
using uSync.BackOffice.Models;
using uSync.BackOffice.Services;
using uSync.BackOffice.Startup;
using uSync.BackOffice.SyncHandlers;
using uSync.BackOffice.SyncHandlers.Models;
using uSync.BackOffice.Tracker;

namespace uSync.Backoffice.Management.Api.Services;

/// <summary>
///  the thing that does the imports, reports, and exports. 
/// </summary>
internal class uSyncManagementService : ISyncManagementService
{
    private readonly ISyncActionService _syncActionService;
    private readonly ISyncManagementCache _syncManagementCache;
    private readonly IHubContext<SyncHub> _hubContext;
    private readonly ISyncConfigService _configService;
    private readonly ISyncVersionFileService _syncVersionFileService;

    private readonly ISyncHandlerFactory _handlerFactory;

    private readonly ILongRunningOperationService _longRunningOperationService;

    private readonly ISyncTrackerService _syncTrackerService;
    private readonly ISyncStartupStatusService _startupStatusService;
    private readonly ILogger<uSyncManagementService> _logger;

    public uSyncManagementService(
        ISyncActionService syncActionService,
        ISyncConfigService configService,
        ISyncVersionFileService syncVersionFileService,
        ISyncManagementCache syncManagementCache,
        IHubContext<SyncHub> hubContext,
        ISyncHandlerFactory handlerFactory,
        ILongRunningOperationService longRunningOperationService,
        ISyncTrackerService syncTrackerService,
        ISyncStartupStatusService startupStatusService,
        ILogger<uSyncManagementService> logger)
    {
        _syncActionService = syncActionService;
        _configService = configService;
        _syncVersionFileService = syncVersionFileService;
        _syncManagementCache = syncManagementCache;
        _hubContext = hubContext;
        _handlerFactory = handlerFactory;
        _longRunningOperationService = longRunningOperationService;
        _syncTrackerService = syncTrackerService;
        _startupStatusService = startupStatusService;
        _logger = logger;
    }

    [Obsolete("Use GetActions(string setName) instead, this will be removed in v18")]
    public List<SyncActionGroup> GetActions()
        => GetActions(_configService.Settings.DefaultSet);

    [Obsolete("Use GetActionsAsync(string setName) instead, this will be removed in v19")]
    public List<SyncActionGroup> GetActions(string setName)
        => GetActionsAsync(setName).Result;

    /// <summary>
    ///  Gets the list of available actions
    /// </summary>
    public async Task<List<SyncActionGroup>> GetActionsAsync(string setName)
    {
        var defaultReport = new SyncActionButton()
        {
            Key = HandlerActions.Report.ToString(),
            Label = HandlerActions.Report.ToString(),
            Look = "secondary",
            Color = "positive"
        };

        var defaultImport = new SyncActionButton()
        {
            Key = HandlerActions.Import.ToString(),
            Label = HandlerActions.Import.ToString(),
            Look = "primary",
            Color = "positive",
            Children = [
                    new() {
                        Key = $"{HandlerActions.Import}",
                        Label= $"{HandlerActions.Import}Force",
                        Force = true
                    }
                ]
        };

        var defaultExport = new SyncActionButton()
        {
            Key = HandlerActions.Export.ToString(),
            Label = HandlerActions.Export.ToString(),
            Look = "primary",
            Color = "default"
        };

        var everythingImport = new SyncActionButton()
        {
            Key = HandlerActions.Import.ToString(),
            Label = HandlerActions.Import.ToString(),
            Look = "primary",
            Color = "positive",
            Children = [
                    new () {
                        Key = HandlerActions.Import.ToString(),
                        Label = $"{HandlerActions.Import}Force",
                        Force = true
                    },
                    new () {
                        Key = HandlerActions.Import.ToString(),
                        Label = $"{HandlerActions.Import}File",
                        File = true
                    }
                ]
        };

        var everythingExport = new SyncActionButton()
        {
            Key = HandlerActions.Export.ToString(),
            Label = HandlerActions.Export.ToString(),
            Look = "primary",
            Color = "default",
            Children = [
                    new () {
                        Key = HandlerActions.Export.ToString(),
                        Label = $"{HandlerActions.Export}Clean",
                        Clean = true
                    },
                    new () {
                        Key = HandlerActions.Export.ToString(),
                        Label = $"{HandlerActions.Export}File",
                        File = true,
                    }
                ]
        };

        List<SyncActionButton> defaultButtons = [defaultReport, defaultImport, defaultExport];
        List<SyncActionButton> everythingButtons = [defaultReport, everythingImport, everythingExport];

        List<SyncActionGroup> actionGroups = [];

        var options = new SyncHandlerOptions(setName)
        {
            Group = _configService.Settings.UIEnabledGroups
        };

        var groups = _handlerFactory.GetValidHandlerGroupsAndIcons(options);

        foreach (var group in groups)
        {
            var groupAlias = group.Key.ToLowerInvariant();

            actionGroups.Add(new SyncActionGroup
            {
                GroupName = $"{group.Key}",
                Icon = group.Value,
                Key = group.Key.ToLowerInvariant(),
                Buttons = defaultButtons,
                LastSync = await _syncTrackerService.GetLastSync(groupAlias)
            });
        }

        if (string.IsNullOrWhiteSpace(_configService.Settings.UIEnabledGroups) ||
            _configService.Settings.UIEnabledGroups.InvariantContains(BackOffice.uSync.EverythingGroupName))
        {
            actionGroups.Add(new SyncActionGroup
            {
                GroupName = "Everything",
                Icon = "icon-paper-plane-alt",
                Key = BackOffice.uSync.EverythingGroupName,
                Buttons = everythingButtons,
                LastSync = await _syncTrackerService.GetLastSync(BackOffice.uSync.EverythingGroupName)

            });
        }

        return actionGroups;
    }


    /// <summary>
    ///  category prefix used for uSync's long-running operations - the action name is
    ///  appended so a Report doesn't block an Import (or vice versa) from starting.
    /// </summary>
    private const string OperationTypePrefix = "uSync";

    private static string GetOperationType(HandlerActions action)
        => $"{OperationTypePrefix}:{action}";

    /// <summary>
    ///  parse the action from a request, only accepting the named actions.
    /// </summary>
    /// <remarks>
    ///  Enum.TryParse also accepts numbers and comma lists that aren't actions.
    /// </remarks>
    private static bool TryGetAction(string? value, out HandlerActions action)
        => Enum.TryParse(value, out action) && Enum.IsDefined(action);

    public async Task<PerformActionResponse> PerformActionAsync(PerformActionRequest actionRequest, IUser? user)
    {
        // the action comes from the request, so it is checked here and only the
        // parsed value is ever logged or echoed back, never the request text.
        if (TryGetAction(actionRequest.Action, out var action) is false)
        {
            _logger.LogWarning("uSync action request rejected, the action is not a known action");
            return new PerformActionResponse
            {
                RequestId = actionRequest.RequestId ?? string.Empty,
                Complete = true,
                InBackground = false,
                Message = "Invalid action"
            };
        }

        if (_configService.Settings.ProcessingMode == SyncProcessingMode.Background)
        {
            return await PerformBackgroundActionAsync(actionRequest, user);
        }

        try
        {
            return await PerformActionInternalAsync(string.IsNullOrWhiteSpace(actionRequest.RequestId), actionRequest, user);
        }
        catch (Exception ex)
        {
            // return the reason, rather than a 500 the backoffice can only report
            // as "a fatal server error" (e.g. two files in the folder share a key).
            _logger.LogError(ex, "uSync {action} failed", action);
            return new PerformActionResponse
            {
                RequestId = actionRequest.RequestId ?? string.Empty,
                Complete = true,
                InBackground = false,
                Message = ex.Message
            };
        }
    }


    private async Task<PerformActionResponse> PerformBackgroundActionAsync(PerformActionRequest actionRequest, IUser? user)
    {
        if (TryGetAction(actionRequest.Action, out var action) is false)
            throw new ArgumentException("Invalid action");

        var requestId = GetRequestId(actionRequest);
        actionRequest.RequestId = requestId.ToString();

        // the operationId doesn't exist yet when RunAsync is called (it's the
        // return value) but the background delegate can start running before
        // RunAsync returns it - so it's handed to ProcessAllActions as a Task
        // that's only completed once we actually have the id, rather than as a
        // plain value that could be read before it's assigned.
        var operationIdSource = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);

        var enqueueAttempt = await _longRunningOperationService.RunAsync(
            GetOperationType(action),
            ct => ProcessAllActions(actionRequest, user, operationIdSource.Task, ct),
            allowConcurrentExecution: false);

        if (enqueueAttempt.Success is false)
        {
            return new PerformActionResponse
            {
                RequestId = requestId.ToString(),
                Complete = true,
                InBackground = false,
                Message = $"A {action} process is already running in the background, please wait for it to complete."
            };
        }

        var operationId = enqueueAttempt.Result;
        operationIdSource.SetResult(operationId);

        _syncManagementCache.RegisterOperation(operationId, requestId);
        await _syncManagementCache.SaveProgressAsync(new SyncManagementProgress
        {
            RequestId = requestId,
            OperationId = operationId,
            Action = action.ToString(),
        });

        return new PerformActionResponse
        {
            RequestId = requestId.ToString(),
            OperationId = operationId.ToString(),
            Complete = true,
            InBackground = true
        };
    }

    public async Task ProcessAllActions(PerformActionRequest request, IUser? user, Task<Guid> operationIdTask, CancellationToken cancellationToken)
    {
        // resolves as soon as PerformBackgroundActionAsync has the id back from
        // RunAsync - virtually instant, but see the comment at that call site
        // for why this can't just be a plain captured value.
        var operationId = await operationIdTask;

        var result = default(PerformActionResponse);

        // this is a break should something get stuck in a loop.
        // in theory there is only ~ 13/14 handlers so 100 means
        // its gone wrong by a bit.
        var count = 0;

        try
        {
            do
            {
                cancellationToken.ThrowIfCancellationRequested();

                result = await PerformActionInternalAsync(count == 0, request, user, operationId);
                request.RequestId = result.RequestId;
                request.StepNumber++;
                count++;
            } while (result.Complete is false && count < 100);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // keep the reason, so the status poll can report it, then let the
            // operation fail as before.
            var progress = await _syncManagementCache.GetProgressForOperationAsync(operationId);
            await _syncManagementCache.SaveProgressAsync(new SyncManagementProgress
            {
                RequestId = progress?.RequestId ?? GetRequestId(request),
                OperationId = operationId,
                Action = progress?.Action ?? request.Action,
                Status = progress?.Status ?? [],
                Actions = progress?.Actions ?? [],
                Complete = true,
                Message = ex.Message
            });
            throw;
        }
    }

    public async Task<SyncOperationStatusResponse> GetOperationStatusAsync(Guid operationId)
    {
        var operationStatus = await _longRunningOperationService.GetStatusAsync(operationId);

        // local cache first (the executing server), falling back to the shared
        // long-running-operation row when this server didn't run it itself -
        // e.g. a status poll landing on a different server behind a load balancer.
        var progress = await _syncManagementCache.GetProgressForOperationAsync(operationId);
        var requestId = progress?.RequestId;

        // GetStatusAsync returns the raw stored status - unlike GetByTypeAsync it does NOT
        // treat an expired Enqueued/Running row as Stale. That matters here specifically:
        // if the server crashes or restarts mid-run, nothing ever moves that row to
        // Failed/Success, so this would otherwise report "Running" forever (until the
        // hourly cleanup job eventually deletes the row) and the client would be stuck
        // polling a run that's never coming back. Cross-check against the staleness-aware
        // lookup so this self-heals within the configured expiration window instead.
        if (operationStatus is LongRunningOperationStatus.Enqueued or LongRunningOperationStatus.Running
            && await IsOperationActiveAsync(operationId) is false)
        {
            operationStatus = LongRunningOperationStatus.Stale;
        }

        if (operationStatus is null)
        {
            return new SyncOperationStatusResponse
            {
                OperationId = operationId.ToString(),
                RequestId = requestId?.ToString(),
                Action = progress?.Action,
                OperationStatus = "NotFound",
                Complete = true,
                Status = progress?.Status,
                Actions = progress?.Actions,
                Message = progress?.Message
            };
        }

        var complete = operationStatus is LongRunningOperationStatus.Success
            or LongRunningOperationStatus.Failed
            or LongRunningOperationStatus.Stale;

        var message = operationStatus switch
        {
            LongRunningOperationStatus.Failed => progress?.Complete is true && string.IsNullOrWhiteSpace(progress.Message) is false
                ? progress.Message
                : "The sync process failed, check the server logs for details.",
            LongRunningOperationStatus.Stale => "The sync process did not report progress in time and is considered stale.",
            _ => progress?.Message
        };

        return new SyncOperationStatusResponse
        {
            OperationId = operationId.ToString(),
            RequestId = requestId?.ToString(),
            Action = progress?.Action,
            OperationStatus = operationStatus.Value.ToString(),
            Complete = complete,
            Status = progress?.Status,
            Actions = progress?.Actions,
            Message = message
        };
    }

    public async Task<SyncRunningOperationResponse> GetRunningOperationAsync()
    {
        var active = await FindActiveOperationAsync();
        if (active is null) return new SyncRunningOperationResponse();

        var (action, operation) = active.Value;

        // local cache first, falling back to the shared row so a "what's running?"
        // check from a different server can still resolve the requestId.
        var requestId = _syncManagementCache.GetRequestIdForOperation(operation.Id)
            ?? (await _syncManagementCache.GetProgressForOperationAsync(operation.Id))?.RequestId;

        return new SyncRunningOperationResponse
        {
            OperationId = operation.Id.ToString(),
            RequestId = requestId?.ToString(),
            Action = action.ToString()
        };
    }

    public async Task<SyncStartupStatusResponse> GetStartupStatusAsync()
    {
        var status = await _startupStatusService.GetAsync();

        return new SyncStartupStatusResponse
        {
            State = status.State.ToString(),
            StartedUtc = status.StartedUtc,
            CompletedUtc = status.CompletedUtc,
            ItemsProcessed = status.ItemsProcessed,
            Changes = status.Changes,
            Errors = status.Errors,
            IsStale = status.IsStale
        };
    }

    /// <summary>
    ///  find the run (if any) currently active on the server, across all action types.
    ///  Backed by <see cref="ILongRunningOperationService.GetByTypeAsync"/>, which -
    ///  unlike <see cref="ILongRunningOperationService.GetStatusAsync"/> - treats an
    ///  Enqueued/Running row whose expiration has passed as gone rather than as still
    ///  active, so this correctly stops finding a run once the server that was
    ///  processing it has crashed/restarted and stopped renewing it.
    /// </summary>
    private async Task<(HandlerActions Action, LongRunningOperation Operation)?> FindActiveOperationAsync()
    {
        foreach (var action in new[] { HandlerActions.Report, HandlerActions.Import, HandlerActions.Export })
        {
            var page = await _longRunningOperationService.GetByTypeAsync(GetOperationType(action), 0, 1);
            var running = page.Items.FirstOrDefault();
            if (running is not null) return (action, running);
        }

        return null;
    }

    /// <summary>
    ///  is this specific operation still active (Enqueued/Running and not expired)?
    ///  Used to re-check a raw <see cref="ILongRunningOperationService.GetStatusAsync"/>
    ///  result, which does not itself account for staleness.
    /// </summary>
    private async Task<bool> IsOperationActiveAsync(Guid operationId)
    {
        foreach (var action in new[] { HandlerActions.Report, HandlerActions.Import, HandlerActions.Export })
        {
            var page = await _longRunningOperationService.GetByTypeAsync(GetOperationType(action), 0, 50);
            if (page.Items.Any(x => x.Id == operationId)) return true;
        }

        return false;
    }

    private async Task<PerformActionResponse> PerformActionInternalAsync(bool isFirstRequest, PerformActionRequest actionRequest, IUser? user, Guid? operationId = null)
    {
        if (TryGetAction(actionRequest.Action, out var action) is false)
            throw new ArgumentException("Invalid action");

        var handlers = _syncActionService.GetActionHandlers(action, actionRequest.Options)
            .ToList();

        Guid requestId = GetRequestId(actionRequest);

        if (isFirstRequest)
        {
            await _syncActionService.StartProcessAsync(new SyncStartActionRequest
            {
                RequestId = requestId,
                Username = user?.Username,
                HandlerAction = action,
                Clean = actionRequest.Options?.Clean ?? false
            });
        }

        uSyncCallbacks callbacks = GetCallbacksFromRequest(actionRequest);

        var handlerOptions = new SyncActionOptions()
        {
            Folders = _configService.GetFolders(),
            Set = actionRequest.Options?.Set ?? _configService.Settings.DefaultSet,
            Group = actionRequest.Options?.Group ?? "all",
            Force = actionRequest.Options?.Force ?? false,
            Actions = [],
        };

        if (actionRequest.StepNumber >= handlers.Count)
        {
            var actions = await PerformFinalSteps(requestId, action, handlerOptions, callbacks, user?.Username);
            return await SummerizeCompleteProcess(actionRequest, action, handlers, requestId, callbacks, actions, operationId);
        }


        handlerOptions.Handler = handlers[actionRequest.StepNumber].Alias;
        var method = GetHandlerMethodAsync(action);

        var results = await method(handlerOptions, callbacks);
        
        _syncManagementCache.CacheItems(requestId, results.Actions, false);
        var allActions = _syncManagementCache.GetCachedActions(requestId);

        var summaries = GetSummaries(action, handlers, actionRequest.StepNumber, allActions);
        await callbacks.RaiseCallbackAsync(new SyncProgressSummary(summaries, "Processing " + action.ToString(), handlers.Count));

        var actionViews = allActions.Where(x => x.Change != Core.ChangeType.Hidden).Select(x => x.AsActionView()).ToList();

        await _syncManagementCache.SaveProgressAsync(new SyncManagementProgress
        {
            RequestId = requestId,
            OperationId = operationId,
            Action = action.ToString(),
            Status = summaries,
            Actions = actionViews,
            Complete = false,
            Message = "Processing " + actionRequest.StepNumber
        });

        return new PerformActionResponse
        {
            RequestId = requestId.ToString(),
            Actions = actionViews,
            Status = summaries,
            Complete = false
        };
    }

    private async Task<PerformActionResponse> SummerizeCompleteProcess(PerformActionRequest actionRequest, HandlerActions action, List<SyncHandlerView> handlers, Guid requestId, uSyncCallbacks callbacks, List<uSyncAction> actions, Guid? operationId = null)
    {
        var finalSummary = GetSummaries(action, handlers, actionRequest.StepNumber + 1, actions);
        var actionViews = actions.Select(x => x.AsActionView()).ToList();

        if (callbacks is not null)
        {
            await callbacks.RaiseCallbackAsync(new SyncProgressSummary(finalSummary, "Completed", handlers.Count));
            await callbacks.RaiseCompleteAsync(requestId, "Sync complete", true, actionViews);
        }

        await _syncManagementCache.SaveProgressAsync(new SyncManagementProgress
        {
            RequestId = requestId,
            OperationId = operationId,
            Action = action.ToString(),
            Status = finalSummary,
            Actions = actionViews,
            Complete = true,
            Message = "Completed"
        });

        // finished.
        return new PerformActionResponse
        {
            RequestId = requestId.ToString(),
            Actions = actionViews,
            Complete = true,
            Status = finalSummary
        };
    }

    private uSyncCallbacks GetCallbacksFromRequest(PerformActionRequest request)
    {
        var hubClient = request.Options?.ClientId == null 
            ? null 
            : new HubClientService(_hubContext, request.Options.ClientId);

        return hubClient?.Callbacks() ?? new uSyncCallbacks(null, null);
    }

    private async Task<List<uSyncAction>> PerformFinalSteps(Guid requestId, HandlerActions action, SyncActionOptions options, uSyncCallbacks callbacks, string? username)
    {
        var finalActions = _syncManagementCache.GetCachedActions(requestId);
        var finalSteps = GetFinalStep(action);

        var request = new SyncFinalActionRequest
        {
            RequestId = requestId,
            HandlerAction = action,
            ActionOptions = options,
            Actions = finalActions,
            Callbacks = callbacks,
            Username = username ?? ""
        };

        List<uSyncAction> actionResults = [.. finalActions];

        foreach (var step in finalSteps)
        {
            request.Actions = actionResults;
            var result = await step(request);
            // merge the actions here...
            actionResults = actionResults.Merge(result.Actions);
        }

        // when complete we clean out our action cache.
        _syncManagementCache.Clear(requestId);

        return [.. actionResults.Where(x => x.Change != Core.ChangeType.Hidden)];
    }

    private List<Func<SyncFinalActionRequest, Task<SyncActionResult>>> GetFinalStep(HandlerActions action)
    {
        var steps = new List<Func<SyncFinalActionRequest, Task<SyncActionResult>>>();

        if (action == HandlerActions.Import)
        {
            steps.Add(_syncActionService.ImportPostAsync);
        }

        steps.Add(_syncActionService.FinishProcessAsync);
        return steps;
    }

    private Guid GetRequestId(PerformActionRequest actionRequest)
    {
        Guid requestId;
        if (string.IsNullOrEmpty(actionRequest.RequestId))
            requestId = _syncManagementCache.GetNewCacheId();
        else if (Guid.TryParse(actionRequest.RequestId, out requestId) is false)
            throw new ArgumentException("requestId invalid format");
        return requestId;
    }

    private static IEnumerable<SyncHandlerSummary> GetSummaries(HandlerActions action, List<SyncHandlerView> handlers, int step, List<uSyncAction> actions)
    {
        var nextStep = step + 1;
        for (int n = 0; n < handlers.Count; n++)
        {
            var handlerActions = actions.Where(x => x.HandlerAlias?.Equals(handlers[n].Alias, StringComparison.OrdinalIgnoreCase) is true).ToList();

            yield return new SyncHandlerSummary
            {
                Name = handlers[n].Name,
                Icon = handlers[n].Icon,
                Status = n < nextStep ? HandlerStatus.Complete :
                      n == nextStep ? HandlerStatus.Processing : HandlerStatus.Pending,
                Changes = handlerActions.CountChanges(),
                InError = handlerActions.ContainsErrors()
            };
        }

        if (action == HandlerActions.Import)
        {
            yield return new SyncHandlerSummary
            {
                Name = $"Post Import",
                Icon = "icon-directions",
                Status = nextStep == handlers.Count ? HandlerStatus.Processing :
                        nextStep > handlers.Count ? HandlerStatus.Complete : HandlerStatus.Pending,
                Changes = 0,
                InError = false
            };
        }
    }


    public Func<SyncActionOptions, uSyncCallbacks, Task<SyncActionResult>> GetHandlerMethodAsync(HandlerActions action)
    {
        return action switch
        {
            HandlerActions.Import => _syncActionService.ImportHandlerAsync,
            HandlerActions.Report => _syncActionService.ReportHandlerAsync,
            HandlerActions.Export => _syncActionService.ExportHandlerAsync,
            _ => throw new InvalidOperationException($"Unknown method {action}"),
        };
    }

    /// <summary>
    ///  compress the uSync folder into a zip file , return the stream
    /// </summary>
    /// <returns></returns>
    public Stream CompressExportFolder()
        => _syncActionService.GetExportFolderAsStream();

    /// <summary>
    ///  take a zip file as a stream expand it over the current uSync folder. 
    /// </summary>
    public UploadImportResult UnpackStream(Stream stream)
        => _syncActionService.UnpackImportFromStreamAsync(stream).GetAwaiter().GetResult();

    public async Task<SyncFileVersionCheckResult> GetSyncFileInfo()
        => await _syncVersionFileService.GetSyncFileInfo(_configService.GetWorkingFolder());

}

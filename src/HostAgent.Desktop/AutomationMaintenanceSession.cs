using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using HostAgent.AutomationCenter;
using HostAgent.Infrastructure.Maintenance;

namespace HostAgent.Desktop;

internal sealed record AutomationMaintenanceReviewRequest(string Volume, RuleConfiguration Configuration,
    Func<bool> Revalidate);

internal enum AutomationMaintenanceStatus { ReviewOpened, PreviewReady, PreviewUnavailable, ActionStarted,
    Moved, NoChange, Blocked, NeedsReview, Closed }

internal sealed record AutomationMaintenanceHistoryEntry(DateTimeOffset AtUtc,string Volume,string? PreviewId,
    AutomationMaintenanceStatus Status,int Moved=0,int Skipped=0,int Blocked=0,int Failed=0,int Cancelled=0,
    int Unknown=0,long? ObservedFreeBytes=null,DateTimeOffset? FreeSpaceMeasuredAtUtc=null);

internal sealed record AutomationMaintenanceReview(Guid Id,AutomationMaintenanceReviewRequest Request,string ScopePath);

// Desktop-session, redacted projection only. The existing maintenance backend's per-item
// durable journal remains the authority/recovery record. No files are read or moved here.
internal sealed class AutomationMaintenanceSession
{
    private static readonly RuleConfiguration Defaults=RuleConfiguration.Default(RuleId.LowFreeSpaceMaintenancePreview);
    private const int MaximumHistory=16;
    private readonly List<AutomationMaintenanceHistoryEntry> _history=[];
    private readonly List<DateTimeOffset> _attempts=[];
    private readonly List<DateTimeOffset> _executions=[];
    private DateTimeOffset? _highWater;
    private AutomationMaintenanceReview? _active;
    private MaintenancePreview? _preview;
    private DateTimeOffset? _startedAt;
    private bool _finished;
    private bool _needsReview;

    internal IReadOnlyList<AutomationMaintenanceHistoryEntry> History=>_history.ToArray();
    internal bool NeedsReview=>_needsReview;

    internal bool CanOpen(DateTimeOffset now)
    {
        if(!ObserveClock(now)||_active is not null||_needsReview)return false;
        _attempts.RemoveAll(x=>now-x>=Defaults.RateWindow);
        _executions.RemoveAll(x=>now-x>=Defaults.RateWindow);
        return _attempts.Count<Defaults.MaxAttemptsPerWindow && _executions.Count<Defaults.MaxExecutionsPerWindow &&
            (_executions.Count==0||now-_executions[^1]>=Defaults.Cooldown);
    }

    internal AutomationMaintenanceReview? TryOpen(AutomationMaintenanceReviewRequest request,string scopePath,DateTimeOffset now)
    {
        if(request is null||request.Configuration is null||!ValidVolume(request.Volume)||
            request.Configuration!=(Defaults with {Enabled=true,PrimaryThreshold=request.Configuration.PrimaryThreshold})||
            !request.Configuration.IsValid(out _)||!ScopeMatches(scopePath,request.Volume)||
            !CanOpen(now)||!Fresh(request))return null;
        var review=new AutomationMaintenanceReview(Guid.NewGuid(),request,scopePath);
        _active=review;_preview=null;_startedAt=null;_finished=false;_attempts.Add(now);
        Record(review,now,AutomationMaintenanceStatus.ReviewOpened);
        return review;
    }

    internal bool CanPreview(AutomationMaintenanceReview review,DateTimeOffset now)=>
        ObserveClock(now)&&IsActive(review)&&!_needsReview&&_startedAt is null&&Fresh(review.Request);

    internal bool RecordPreview(AutomationMaintenanceReview review,MaintenancePreview? preview,DateTimeOffset now)
    {
        if(!IsActive(review)||_startedAt is not null)return false;
        var valid=CanPreview(review,now)&&ValidPreview(review,preview,now);
        _preview=valid?preview:null;
        Record(review,now,valid?AutomationMaintenanceStatus.PreviewReady:AutomationMaintenanceStatus.PreviewUnavailable,
            valid?preview!.Id:null);
        return valid;
    }

    // Only the explicit preview-specific UI click may call TryBegin. Backend still
    // verifies scope/file identity and approval and consumes the one-shot preview itself.
    internal bool CanConfirm(AutomationMaintenanceReview review,MaintenancePreview? preview,DateTimeOffset now)=>
        IsActive(review)&&!_needsReview&&_startedAt is null&&ReferenceEquals(preview,_preview)&&
        ValidPreview(review,preview,now);

    internal bool TryBegin(AutomationMaintenanceReview review,MaintenancePreview? preview,DateTimeOffset now)
    {
        if(!IsActive(review)||_startedAt is not null)return false;
        if(!CanConfirm(review,preview,now)||!ObserveClock(now)||!Fresh(review.Request))
        {
            Record(review,now,AutomationMaintenanceStatus.Blocked,_preview?.Id);
            _preview=null;
            return false;
        }
        _executions.RemoveAll(x=>now-x>=Defaults.RateWindow);
        if(_executions.Count>=Defaults.MaxExecutionsPerWindow||
            (_executions.Count>0&&now-_executions[^1]<Defaults.Cooldown))
        {
            Record(review,now,AutomationMaintenanceStatus.Blocked,_preview?.Id);
            _preview=null;
            return false;
        }
        _startedAt=now;_executions.Add(now);
        Record(review,now,AutomationMaintenanceStatus.ActionStarted,preview!.Id);
        return true;
    }

    internal void Complete(AutomationMaintenanceReview review,MaintenanceResult result,DateTimeOffset now)
    {
        if(!IsActive(review)||_startedAt is null||_finished)return;
        if(!ObserveClock(now)||result is null||result.Items is null||result.Moved<0||result.Skipped<0||
            result.Restored!=0||result.JournalWarnings<0||
            result.Moved!=result.Items.Count(x=>x.State==MaintenanceActionStates.Moved))
        { Fail(review,now);return; }
        var uncertain=result.Unknown>0||result.JournalWarnings>0||result.Failed>0||result.Cancelled>0||
            (result.Moved>0&&result.Blocked>0)||result.Code is "quarantine_outcome_unknown" or "quarantine_recovery_required"
            or "quarantine_partial_blocked_recovery_required" or "quarantine_cancelled_partial" or "quarantine_partial_failure";
        var status=uncertain?AutomationMaintenanceStatus.NeedsReview:result.Moved>0?AutomationMaintenanceStatus.Moved:
            result.Code is "quarantine_empty" or "quarantine_no_files_moved"?AutomationMaintenanceStatus.NoChange:
            AutomationMaintenanceStatus.Blocked;
        _finished=true;if(uncertain)_needsReview=true;
        var observed=result.FreeSpace is {AvailableBytes:>=0,MeasuredAtUtc:{ } measured}&&
            measured>=_startedAt.Value&&measured<=now&&result.Moved>0?result.FreeSpace:null;
        Record(review,now,status,_preview?.Id,result,observed);
    }

    internal void Fail(AutomationMaintenanceReview review,DateTimeOffset now)
    {
        if(!IsActive(review)||_startedAt is null||_finished)return;
        _finished=true;_needsReview=true;
        Record(review,now,AutomationMaintenanceStatus.NeedsReview,_preview?.Id);
    }

    internal void Close(AutomationMaintenanceReview review,DateTimeOffset now)
    {
        if(!IsActive(review))return;
        if(_startedAt is not null&&!_finished)Fail(review,now);
        else if(_startedAt is null)Record(review,now,AutomationMaintenanceStatus.Closed,_preview?.Id);
        _active=null;_preview=null;_startedAt=null;_finished=false;
    }

    private bool IsActive(AutomationMaintenanceReview review)=>ReferenceEquals(review,_active);
    private bool ObserveClock(DateTimeOffset now)
    {
        if(now<=DateTimeOffset.UnixEpoch||now.Offset!=TimeSpan.Zero||(_highWater is { } high&&now<high))return false;
        _highWater=now;return true;
    }
    private static bool Fresh(AutomationMaintenanceReviewRequest request)
    {try{return request.Revalidate();}catch{return false;}}
    private static bool ValidVolume(string volume)=>volume is {Length:2}&&char.IsAsciiLetter(volume[0])&&volume[1]==':';
    private static bool ScopeMatches(string path,string volume)
    {
        try{return Path.IsPathFullyQualified(path)&&string.Equals(Path.GetPathRoot(path)?.TrimEnd('\\'),volume,StringComparison.OrdinalIgnoreCase);}
        catch(ArgumentException){return false;}
    }
    private static bool ValidPreview(AutomationMaintenanceReview review,MaintenancePreview? preview,DateTimeOffset now)=>
        preview is not null&&Guid.TryParseExact(preview.Id,"D",out var id)&&id!=Guid.Empty&&
        preview.ScopeVolumeId.HasValue&&!string.IsNullOrWhiteSpace(preview.ScopeIdentity)&&
        string.Equals(review.ScopePath,preview.ScopePath,StringComparison.OrdinalIgnoreCase)&&
        ScopeMatches(preview.ScopePath,review.Request.Volume)&&preview.Items is {Count:>0}&&
        MaintenanceWindow.HasPlausiblePreviewExpiry(preview,now);

    private void Record(AutomationMaintenanceReview review,DateTimeOffset now,AutomationMaintenanceStatus status,
        string? previewId=null,MaintenanceResult? result=null,MaintenanceFreeSpaceReadback? space=null)
    {
        if(_history.Count==MaximumHistory)_history.RemoveAt(0);
        _history.Add(new(now,review.Request.Volume,previewId,status,result?.Moved??0,result?.Skipped??0,
            result?.Blocked??0,result?.Failed??0,result?.Cancelled??0,result?.Unknown??0,
            space?.AvailableBytes,space?.MeasuredAtUtc));
    }
}

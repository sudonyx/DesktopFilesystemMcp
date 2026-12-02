using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;

public sealed record StepEvent(int Revision, string StepId, string Outcome, string? ChangeSetId, string? SnapshotHash, string? CheckStatus);
public sealed record WorkflowRun(string WorkflowId, string Feature, string CheckName, string PlaybookHash,
    Dictionary<string,string> Steps, string Position, string? ChangeSetId, List<StepEvent> History);
public sealed record WorkflowView(string WorkflowId, string Feature, string CheckName, string PlaybookHash,
    int Revision, string StepId, string Instructions, string? ChangeSetId, List<StepEvent> History);

public sealed partial class FileTools
{
    [McpServerTool(Name="start_workflow", Destructive=false), Description("Start a durable project feature workflow. Generate a new GUID workflowId for a new job and reuse it on retry. Save the ID for future chats. Pins workspace workflow.md or bundled default.")]
    public Task<WorkflowView> StartWorkflow(string workflowId, string feature, string checkName) =>
        files.StartWorkflow(workflowId, feature, checkName);

    [McpServerTool(Name="get_next_step", ReadOnly=true), Description("Resume a workflow by ID. Return the current instruction, revision and previous outcomes. Repeated reads do not advance the run. At review, present results and stop.")]
    public WorkflowView GetNextStep(string workflowId) => files.Next(workflowId);

    [McpServerTool(Name="complete_step", Destructive=false), Description("Record inspect, stage or verify completion using the returned stepId and revision. Exact retries are safe. Stage requires a pending changeSetId. Verify uses the recorded server check. Review is a stopping point.")]
    public WorkflowView CompleteStep(string workflowId, string stepId, int revision, string outcome, string? changeSetId=null) =>
        files.Complete(workflowId, stepId, revision, outcome, changeSetId);
}

internal sealed partial class ChangeSets
{
    internal (SetReview? Review, CheckResult? Check) WorkflowEvidence(string id)
    {
        try { var entry = Lookup(id); return (entry.Review,entry.LastCheck); }
        catch (ArgumentException) { return (null,null); }
    }
}

public sealed partial class DemoFiles
{
    private static readonly string[] StepOrder = ["inspect","stage","verify","review"];
    private static readonly JsonSerializerOptions WorkflowJson = new() { WriteIndented = true };

    private string RunPath(string id)
    {
        if (!Guid.TryParse(id, out var guid)) throw new ArgumentException("Use a GUID workflow ID.");
        CheckAncestors();
        var folder = Path.Combine(root,".mcp-workflows");
        var path = Path.Combine(folder,guid.ToString("N")+".json");
        foreach (var item in new[]{folder,path,path+".lock"})
        {
            try
            {
                if (File.GetAttributes(item).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Linked workflow state is unsupported.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return path;
    }

    private static WorkflowRun Load(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return JsonSerializer.Deserialize<WorkflowRun>(stream) ?? throw new IOException("Invalid workflow record.");
    }

    private static void Save(string path, WorkflowRun run)
    {
        var temp = path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using (var file = new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                JsonSerializer.Serialize(file,run,WorkflowJson);
                file.Flush(true);
            }
            File.Move(temp,path,true);
        }
        finally { File.Delete(temp); }
    }

    public async Task<WorkflowView> StartWorkflow(string id,string feature,string checkName)
    {
        var path = RunPath(id);
        if (string.IsNullOrWhiteSpace(feature) || feature.Length > 4000) throw new ArgumentException("Provide a feature description up to 4000 characters.");
        if (checkName is not ("cargo-test" or "cargo-fmt" or "dotnet-build" or "dotnet-test")) throw new ArgumentException("Unknown check.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var lease = new FileStream(path+".lock",FileMode.OpenOrCreate,FileAccess.Write,FileShare.None);
        if (File.Exists(path))
        {
            var existing = Load(path);
            if (feature != existing.Feature || checkName != existing.CheckName) throw new ArgumentException("ID already belongs to another job.");
            return View(existing);
        }
        string playbook;
        try { playbook = await Read("workflow.md"); }
        catch (FileNotFoundException)
        {
            using var stream = typeof(DemoFiles).Assembly.GetManifestResourceStream("workflow.example.md")!;
            using var reader = new StreamReader(stream);
            playbook = await reader.ReadToEndAsync();
        }
        if (playbook.Length > 32000) throw new ArgumentException("Playbook exceeds 32000 characters.");
        var headers = Regex.Matches(playbook, @"(?m)^## [^\r\n]*\[(?<id>[a-z]+)\][ \t]*\r?$");
        if (!headers.Select(h=>h.Groups["id"].Value).SequenceEqual(StepOrder))
            throw new ArgumentException("Use four ## headings ending in [inspect], [stage], [verify], [review], in order.");
        var steps = new Dictionary<string,string>();
        for (int i=0;i<headers.Count;i++)
        {
            var end = i+1 < headers.Count ? headers[i+1].Index : playbook.Length;
            steps[StepOrder[i]] = playbook[(i == 0 ? 0 : headers[i].Index)..end].Trim();
        }
        var run = new WorkflowRun(Guid.Parse(id).ToString("N"),feature,checkName,EditPreviews.Hash(playbook),steps,"inspect",null,[]);
        Save(path,run);
        return View(run);
    }

    private WorkflowView View(WorkflowRun run)
    {
        var step = run.Position;
        string note = "";
        if (step is "verify" or "review")
        {
            var review = Sets.WorkflowEvidence(run.ChangeSetId!).Review;
            var state = review?.Status;
            if (state == "Applied") step = "applied";
            else if (state == "Superseded")
            {
                step = "stage";
                note = $"Record the revised change-set ID {review!.SupersededBy} and verify that revision. ";
            }
            else if (state != "Pending")
            {
                // A recovery record indicates apply may have started before the server restarted.
                step = state != null || File.Exists(Path.Combine(root,".change-recovery",run.ChangeSetId+".json"))
                    ? "inspect_receipt" : "stage";
                note = step == "stage" ? "Previous change set expired. Stage and verify a fresh proposal. " : "";
            }
        }
        string instruction = run.Steps.GetValueOrDefault(step) ??
            (step=="applied" ? "The change set was applied. Stop." : "Stop and inspect the execution and recovery record before continuing.");
        return new(run.WorkflowId,run.Feature,run.CheckName,run.PlaybookHash,run.History.Count,step,note+instruction,run.ChangeSetId,run.History);
    }

    public WorkflowView Next(string id) => View(Load(RunPath(id)));

    public WorkflowView Complete(string id,string step,int revision,string outcome,string? changeSetId)
    {
        if (string.IsNullOrWhiteSpace(outcome) || outcome.Length>4000) throw new ArgumentException("Provide a short outcome.");
        var path = RunPath(id);
        using var lease = new FileStream(path+".lock",FileMode.OpenOrCreate,FileAccess.Write,FileShare.None);
        var run = Load(path);
        var current = View(run);
        if (revision >= 0 && revision < current.Revision)
        {
            var previous = run.History[revision];
            if (previous.StepId==step && previous.Outcome==outcome && previous.ChangeSetId==changeSetId) return current;
        }
        if (step!=current.StepId || revision!=current.Revision) throw new ArgumentException("Stale step or revision. Call get_next_step.");
        string? hash = null, checkStatus = null;
        var next = step switch {
            "inspect" => "stage",
            "stage" when changeSetId!=null && Sets.WorkflowEvidence(changeSetId).Review?.Status=="Pending" => "verify",
            "verify" => "review",
            _ => throw new ArgumentException("Cannot complete this step. Staging requires a live pending proposal.")
        };
        if (step!="stage" && changeSetId!=null) throw new ArgumentException("Only stage accepts changeSetId.");
        if (step=="verify")
        {
            var result = Sets.WorkflowEvidence(run.ChangeSetId!).Check;
            if (result?.CheckName!=run.CheckName) throw new ArgumentException("Run the selected check on the staged proposal first.");
            if (result.Status=="Failed") next="stage";
            else if (result.Status!="Passed") throw new ArgumentException("Resolve the verification blocker and retry the check.");
            hash=result.SnapshotHash; checkStatus=result.Status;
        }
        run.History.Add(new(revision,step,outcome,changeSetId,hash,checkStatus));
        run=run with { Position=next,ChangeSetId=step=="stage"?changeSetId:run.ChangeSetId };
        Save(path,run);
        return View(run);
    }
}

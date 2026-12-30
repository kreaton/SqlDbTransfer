using System.Data.Common;
using SqlDbTransfer.Core.Schema;

namespace SqlDbTransfer.Core;

internal static class ViewCopier
{
    /// <summary>Creates views, retrying failures because one view may depend on a later one.</summary>
    public static async Task CopyAsync(IReadOnlyList<ViewSchema> views, TransferSession session, Func<ViewSchema, Task> create)
    {
        var pending = views.ToList();
        while (pending.Count > 0)
        {
            var failed = new List<(ViewSchema View, string Error)>();
            foreach (var view in pending)
            {
                try
                {
                    await create(view);
                    session.Info(view.Name, "View created from the original SQL. Check its results: some functions and operators behave differently.");
                }
                catch (DbException ex)
                {
                    failed.Add((view, ex.Message));
                }
            }
            if (failed.Count == pending.Count)
            {
                foreach (var (view, error) in failed) session.Warn(view.Name, $"View was skipped: {error}");
                return;
            }
            pending = [.. failed.Select(f => f.View)];
        }
    }
}

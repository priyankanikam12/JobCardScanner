using JobCardScanner.Api.Data;
using JobCardScanner.Api.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace JobCardScanner.Api.Services;

/// <summary>
/// 2026-12-14: the SERVER side of Admin: Menu Access -> Action access. For a write request (POST = Edit, PUT/PATCH = Update, DELETE = Delete) to a controller that belongs to a sidebar page, the signed-in role must
/// be allowed that action on that page - but ONLY when an admin saved an Action-access row for that page + role. No row = allowed, exactly as before. System Admin is never blocked. GET (View) is not enforced here:
/// the sidebar / page visibility already controls who sees a page, and several pages read each other's data, so blocking reads would break unrelated screens; View and Print are applied in the web app.
/// </summary>
public sealed class ActionAccessFilter : IAsyncActionFilter
{
    // controller name -> sidebar key (NAV_ITEMS key in web/src/components/StaffLayout.tsx). A controller not listed here is never blocked.
    private static readonly Dictionary<string, string> NavKeyByController = new(StringComparer.OrdinalIgnoreCase)
    {
        ["JobCards"] = "jobcards",
        ["RepairBillDocs"] = "repair-bill-new",
        ["MaterialTransferDocs"] = "material-transfer-bill",
        ["PartUpload"] = "part-upload",
        ["PartStockTransfer"] = "part-upload",
        ["LabourMaster"] = "labour-master",
        ["ServiceMenuMaster"] = "service-menu-master",
        ["ComplaintMaster"] = "complaint-master",
        ["DocPrefixMaster"] = "prefix-master",
        ["LedgerMaster"] = "ledger-master",
        ["ItemMaster"] = "item-master",
        ["Attendance"] = "attendance",
        ["Technicians"] = "technician-employees",
        ["ServiceHistoryOverrides"] = "service-history",
        ["WorkflowStages"] = "admin-workflow",
    };

    private readonly JobCardScannerDbContext _db;
    private readonly ICurrentUserService _user;

    public ActionAccessFilter(JobCardScannerDbContext db, ICurrentUserService user) { _db = db; _user = user; }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var method = context.HttpContext.Request.Method;
        var action = method switch
        {
            "POST" => "edit",
            "PUT" or "PATCH" => "update",
            "DELETE" => "delete",
            _ => null,
        };
        if (action is not null && _user.IsStaff && _user.Role is { } role && role != StaffRole.SystemAdmin
            && context.ActionDescriptor is ControllerActionDescriptor cad && NavKeyByController.TryGetValue(cad.ControllerName, out var navKey))
        {
            var rows = await ActionAccessStore.GetAsync(_db, context.HttpContext.RequestAborted);
            var mine = rows.Where(r => r.NavKey == navKey && string.Equals(r.Role, role.ToString(), StringComparison.OrdinalIgnoreCase)).ToList();
            if (mine.Count > 0 && !mine.Any(r => ActionAccessStore.Split(r.Actions).Contains(action)))
            {
                context.Result = new ObjectResult(new { code = "ACTION_NOT_ALLOWED", message = $"Your role is not allowed to {action} on this page (Admin: Menu Access -> Action access)." }) { StatusCode = 403 };
                return;
            }
        }
        await next();
    }
}

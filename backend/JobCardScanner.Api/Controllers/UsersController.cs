using System.Text.Json;
using JobCardScanner.Api.Auth;
using JobCardScanner.Api.Data;
using JobCardScanner.Api.Dtos;
using JobCardScanner.Api.Models;
using JobCardScanner.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace JobCardScanner.Api.Controllers;

/// <summary>Staff user administration - Dealer Admin manages their own dealer's users,
/// Corporate/System Admin can manage across all dealers. Also backs the "Employees" section of
/// Admin -> Users (2026-09-17) - Designation/Work Area/State/City/Pincode/DOJ fields, all optional
/// so the older Azure AD sync / manual-add panels keep working unchanged.</summary>
[ApiController]
[Route("api/users")]
[Authorize(Policy = Policies.Staff)]
public class UsersController : ControllerBase
{
    private readonly JobCardScannerDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IAuditLogService _audit;

    public UsersController(JobCardScannerDbContext db, ICurrentUserService currentUser, IAuditLogService audit)
    {
        _db = db;
        _currentUser = currentUser;
        _audit = audit;
    }

    private bool IsCorporateOrSystem => _currentUser.Role is StaffRole.CorporateAdmin or StaffRole.SystemAdmin;

    /// <summary>Designation -> Role, so an Employee created here can actually pass this app's
    /// [Authorize(Policy=...)] checks. See User.Designation's doc comment for why "Mechanic" maps
    /// to ServiceAdvisor and not the seemingly-closer StaffRole.Technician: Program.cs's policy
    /// table (ServiceAdvisorUp/WorkshopManagerUp/etc) does NOT include Technician in ANY named
    /// policy - only the bare "any authenticated staff" Policies.Staff - so a Technician-role user
    /// cannot create a job card, cannot open Material Transfer or Repair Bill, cannot do most of
    /// what this app's Job Card Wizard/detail pages require. ServiceAdvisor is the lowest role
    /// that actually satisfies ServiceAdvisorUp (Create Job Card, Material Transfer, Repair Bill,
    /// Part/Labour suggestion, ...), so that's what "Mechanic" resolves to.
    ///
    /// 2026-09-24 CHANGE ("that Supervisor login which we create from Dealer Employees"):
    /// "Supervisor" now maps to the new, distinct StaffRole.Supervisor - it used to map to
    /// StaffRole.WorkshopManager (a plain alias). Supervisor keeps the same ServiceAdvisorUp/
    /// WorkshopManagerUp access WorkshopManager already had (see Program.cs's policy table), PLUS
    /// exclusive access to the new Technician Employee tab that WorkshopManager does not get - see
    /// StaffRole.Supervisor's own doc comment. FACT, worth restating here: this mapping only runs
    /// at Create/Update time (below) - it does NOT retroactively touch any User row already saved
    /// with Role=WorkshopManager from the OLD mapping; that row keeps WorkshopManager (and does
    /// not gain the new Technician-tab access) until someone next edits/re-saves it on the
    /// Employees page. Returns null (caller keeps whatever Role was explicitly supplied) for a
    /// designation this map doesn't recognise.</summary>
    private static StaffRole? RoleForDesignation(string? designation) => designation?.Trim() switch
    {
        "Mechanic" => StaffRole.ServiceAdvisor,
        "Supervisor" => StaffRole.Supervisor,
        _ => null,
    };

    private static string? SerializeLocationCodes(IReadOnlyList<string>? codes) =>
        codes is null || codes.Count == 0 ? null : JsonSerializer.Serialize(codes.Select(c => c.Trim()).Where(c => c.Length > 0).Distinct().ToList());

    private static IReadOnlyList<string> DeserializeLocationCodes(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<string>();
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>(); }
        catch { return Array.Empty<string>(); } // tolerate hand-edited/corrupt data rather than 500 the whole list
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] Guid? dealerId)
    {
        var q = _db.Users.AsNoTracking().Include(u => u.Dealer).AsQueryable();
        if (!IsCorporateOrSystem) q = q.Where(u => u.DealerId == _currentUser.DealerId);
        else if (dealerId.HasValue) q = q.Where(u => u.DealerId == dealerId);

        var users = await q.OrderBy(u => u.Name).ToListAsync();
        return Ok(users.Select(u => new
        {
            u.Id,
            u.Name,
            u.Email,
            u.Mobile,
            Role = u.Role.ToString(),
            u.DealerId,
            DealerName = u.Dealer?.Name,
            u.Active,
            u.AvatarColor,
            u.LastLoginAt,
            AuthType = u.AuthType.ToString(),
            u.State,
            u.City,
            u.Pincode,
            u.DateOfJoining,
            u.Designation,
            WorkLocationCodes = DeserializeLocationCodes(u.WorkLocationCodes),
        }));
    }

    /// <summary>
    /// 2026-11-29 ("access not set up yet" for prayash.jha, lakshy.nigam, shivaraj.sh ...): TenantIsolationFilter refuses EVERY request of a non-corporate login whose token has no
    /// app_dealer_id ("this login has no dealer assigned"), including GET /api/auth/me - so the person signs in and then sees "Access not set up yet / You are not allowed to access another
    /// dealer's data". These logins had Role = ServiceAdvisor (or similar) and Work Area locations ticked, but Dealer = All (DealerId null). Only CorporateAdmin / SystemAdmin may have no dealer.
    /// When the saved login is not org-wide and has no dealer, take the dealer that owns its Work Area location(s) (DealerLocations); if that is not possible, refuse the save with a clear message.
    /// </summary>
    /// <summary>2026-12-04: the message to refuse a save with when it ADDS an inactive location (dbo.DealerLocations.IsActive = 0) to a Work Area; null when fine. Codes the user already had are not checked.</summary>
    private async Task<string?> RejectNewInactiveLocationsAsync(IEnumerable<string>? requested, IEnumerable<string>? current, CancellationToken ct)
    {
        if (requested is null) return null;
        var have = new HashSet<string>((current ?? Array.Empty<string>()).Select(c => c.Trim()), StringComparer.OrdinalIgnoreCase);
        var added = requested.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).Where(c => !have.Contains(c)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (added.Count == 0) return null;
        var inactive = await _db.DealerLocations.AsNoTracking().Where(l => !l.IsActive && added.Contains(l.LocationCode)).Select(l => l.LocationCode).ToListAsync(ct);
        return inactive.Count == 0 ? null : $"Inactive location(s) cannot be assigned: {string.Join(", ", inactive)}. Activate the location first (Part Upload page > Locations).";
    }

    private async Task<string?> EnsureDealerAsync(User user, CancellationToken ct)
    {
        if (user.Role is StaffRole.CorporateAdmin or StaffRole.SystemAdmin) return null;
        if (user.DealerId.HasValue) return null;

        var codes = DeserializeLocationCodes(user.WorkLocationCodes).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList();
        if (codes.Count > 0)
        {
            var dealerIds = await _db.DealerLocations.AsNoTracking()
                .Where(l => codes.Contains(l.LocationCode) && l.DealerId != null)
                .Select(l => l.DealerId!.Value).Distinct().ToListAsync(ct);
            if (dealerIds.Count == 1) { user.DealerId = dealerIds[0]; return null; }
            if (dealerIds.Count > 1)
                return "The selected Work Area locations belong to more than one dealer. Pick one dealer for this employee (a login can work for only one dealer).";

            var dealerCodes = await _db.DealerLocations.AsNoTracking()
                .Where(l => codes.Contains(l.LocationCode) && l.DealerCode != null)
                .Select(l => l.DealerCode!).Distinct().ToListAsync(ct);
            if (dealerCodes.Count > 0)
            {
                var ids = await _db.Dealers.AsNoTracking()
                    .Where(d => d.BaplDmsDealerCode != null && dealerCodes.Contains(d.BaplDmsDealerCode))
                    .Select(d => d.Id).Distinct().ToListAsync(ct);
                if (ids.Count == 1) { user.DealerId = ids[0]; return null; }
            }
        }
        return "A dealer is required for this role. Select the Dealer for this employee - only Corporate Admin / System Admin logins can be saved without a dealer.";
    }

    [HttpPost]
    public async Task<IActionResult> Create(CreateUserRequest req)
    {
        if (!IsCorporateOrSystem && req.DealerId != _currentUser.DealerId)
            return Forbid();
        if (await _db.Users.AnyAsync(u => u.Email.ToLower() == req.Email.ToLower()))
            return Conflict(new { message = "A user with this email already exists." });
        if (req.AuthType == UserAuthType.Local && string.IsNullOrWhiteSpace(req.Password))
            return BadRequest(new { message = "A password is required for local (Dealer / Workshop Login) users." });

        var user = new User
        {
            Name = req.Name,
            Email = req.Email,
            Mobile = req.Mobile,
            Role = RoleForDesignation(req.Designation) ?? req.Role,
            DealerId = req.DealerId,
            AuthType = req.AuthType,
            PasswordHash = req.AuthType == UserAuthType.Local ? PasswordHasher.Hash(req.Password!) : null,
            MustChangePassword = req.AuthType == UserAuthType.Local,
            State = req.State,
            City = req.City,
            Pincode = req.Pincode,
            DateOfJoining = req.DateOfJoining,
            Designation = req.Designation,
            WorkLocationCodes = SerializeLocationCodes(req.WorkLocationCodes),
        };
        var inactiveProblem = await RejectNewInactiveLocationsAsync(req.WorkLocationCodes, new List<string>(), HttpContext.RequestAborted);
        if (inactiveProblem is not null) return BadRequest(new { message = inactiveProblem });
        var dealerProblem = await EnsureDealerAsync(user, HttpContext.RequestAborted);
        if (dealerProblem is not null) return BadRequest(new { message = dealerProblem });
        _db.Users.Add(user);
        await _db.SaveChangesAsync();
        await _audit.LogAsync("User.Create", "User", user.Id.ToString(), new { user.Email, user.Role, user.Designation });
        return CreatedAtAction(nameof(List), new { }, new { user.Id });
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, UpdateUserRequest req)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == id);
        if (user is null) return NotFound();
        if (!IsCorporateOrSystem && user.DealerId != _currentUser.DealerId) return Forbid();

        if (req.Name is not null) user.Name = req.Name;
        if (req.Mobile is not null) user.Mobile = req.Mobile;
        if (req.Role.HasValue) user.Role = req.Role.Value;
        if (req.DealerId.HasValue) user.DealerId = req.DealerId;
        if (req.Active.HasValue) user.Active = req.Active.Value;
        if (req.State is not null) user.State = req.State;
        if (req.City is not null) user.City = req.City;
        if (req.Pincode is not null) user.Pincode = req.Pincode;
        if (req.DateOfJoining.HasValue) user.DateOfJoining = req.DateOfJoining;
        if (req.Designation is not null)
        {
            user.Designation = req.Designation;
            var mappedRole = RoleForDesignation(req.Designation);
            // Designation drives Role unless Role was also explicitly sent - but never DEMOTE an admin login (DealerAdmin / CorporateAdmin / SystemAdmin): saving such an
            // account on the Employees page with Designation "Supervisor" used to silently turn it into a Supervisor (2026-10-14).
            var isAdminLogin = user.Role is StaffRole.DealerAdmin or StaffRole.CorporateAdmin or StaffRole.SystemAdmin;
            if (mappedRole.HasValue && !req.Role.HasValue && !isAdminLogin) user.Role = mappedRole.Value;
            // var mappedRole = RoleForDesignation(req.Designation);
            // if (mappedRole.HasValue && !req.Role.HasValue) user.Role = mappedRole.Value; // Designation drives Role unless Role was also explicitly sent
        }
        if (req.WorkLocationCodes is not null)
        {
            // 2026-12-04 ("only active locations can be assigned to a user"): a location that is inactive cannot be ADDED to a Work Area. Locations the user already has stay (they can be removed, not re-saved blind).
            var problem = await RejectNewInactiveLocationsAsync(req.WorkLocationCodes, DeserializeLocationCodes(user.WorkLocationCodes), HttpContext.RequestAborted);
            if (problem is not null) return BadRequest(new { message = problem });
            user.WorkLocationCodes = SerializeLocationCodes(req.WorkLocationCodes);
        }
        if (!string.IsNullOrWhiteSpace(req.Password))
        {
            if (user.AuthType != UserAuthType.Local)
                return BadRequest(new { message = "A password can only be set for local (Dealer / Workshop Login) users." });
            user.PasswordHash = PasswordHasher.Hash(req.Password);
        }

        var dealerProblem = await EnsureDealerAsync(user, HttpContext.RequestAborted);
        if (dealerProblem is not null) return BadRequest(new { message = dealerProblem });
        await _db.SaveChangesAsync();
        await _audit.LogAsync("User.Update", "User", user.Id.ToString());
        return Ok(new { user.Id });
    }

    /// <summary>
    /// DELETE /api/users/{id} - permanent removal, distinct from the existing Active toggle
    /// (soft-deactivate, still available via PUT .../active) - the Employees grid's "Delete"
    /// action. Refuses to delete the caller's own account (would lock them out of the page that
    /// just deleted them) and, same as Update, a non-corporate admin can only delete their own
    /// dealer's users.
    /// </summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        if (_currentUser.UserId == id)
            return BadRequest(new { message = "You cannot delete your own account." });

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == id);
        if (user is null) return NotFound();
        if (!IsCorporateOrSystem && user.DealerId != _currentUser.DealerId) return Forbid();

        _db.Users.Remove(user);
        await _db.SaveChangesAsync();
        await _audit.LogAsync("User.Delete", "User", id.ToString(), new { user.Email });
        return NoContent();
    }
}

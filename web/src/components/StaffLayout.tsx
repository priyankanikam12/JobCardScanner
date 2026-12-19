// web\src\components\StaffLayout.tsx
import { useEffect, useRef, useState, type MouseEvent as ReactMouseEvent } from 'react'
import { NavLink, Outlet, useLocation, useNavigate } from 'react-router-dom'
import { useMsal } from '@azure/msal-react'
import { useStaffAuth } from '../auth/StaffAuthContext'
import { dealerLogout } from '../services/dealerAuthService'
import { checkOutBeforeLogout } from '../services/attendanceCheckin'
import { revokeStaffSession } from '../lib/sessionRevoke'
import { AppUpdateBanner } from './AppUpdateBanner'
import { QuickSearch } from './QuickSearch'
import { staffApi } from '../api/client'
import type { StaffRole } from '../types'
// 2026-09-18 "in place of JobCardScanner i want add web\src\assets\BGauss_Logo.png": this file lives
// at src/components/StaffLayout.tsx, one level up from src/ - so the correct relative path is
// '../assets/...', NOT '../../assets/...' (that extra '../' is what broke the earlier attempt: from
// this file, two levels up lands outside src/ entirely, at web/assets/, which doesn't exist -
// LoginPage.tsx/ForceChangePasswordPage.tsx use '../../assets/...' correctly because THEY live one
// directory deeper, at src/pages/staff/).
import bgaussLogo from '../assets/BGauss_Logo.png'

// Exported (2026-09-18 "in dashboardpage add this all page landing page linking") so
// DashboardPage.tsx's "All Pages" quick-links grid can reuse this SAME list/role-gating instead of
// keeping a second, easily-drifting copy of every route+icon+role rule - this is the one place a
// new sidebar page's roles get defined, and the dashboard link for it just follows automatically.
export interface NavItem {
  to: string
  label: string
  /** 2026-09-18: shown alone in the collapsed desktop icon rail (see .sidebar's comment in
   * global.css) - the label is hidden in that state, so every item needs a recognizable icon. */
  icon: string
  roles?: StaffRole[]
  /** One-line description shown on DashboardPage's "All Pages" cards only - the sidebar itself
   * never renders this, so it's fine to leave off items added before the dashboard linking existed
   * (falls back to the bare label there). */
  subtitle?: string
  /** 2026-09-29 (SECTION 155, "sidebar menu acces provide page"): stable identity for this item,
   * independent of its route/label (either of which could change later) - used as the key into
   * GET /api/menu-access's role overrides below, and as the row identity on the new Admin: Menu
   * Access page. Derived automatically from `to` (see navKeyOf below) so every existing item gets
   * one without having to hand-write 17 of them - a new item just needs `to` set as usual. */
  key: string
}

/** '/admin/users' -> 'admin-users', '/part-upload' -> 'part-upload' - see NavItem.key's doc
 * comment. Deliberately deterministic from `to` alone so it can't drift out of sync with a
 * relabeled/rerouted item. */
function navKeyOf(to: string): string {
  return to.replace(/^\//, '').replace(/\//g, '-')
}

// 2026-09-30 (SECTION 162, "real access lock" for Supervisor - confirmed explicitly: Supervisor
// logins should ONLY see/use Dashboard, Job Cards and Attendance, not just have those 3 pinned to
// the top with everything else still reachable). Every `roles` array below that used to include
// 'Supervisor' has it removed, and every item that had NO `roles` at all (meaning "everyone",
// including Supervisor) now gets an explicit list of every OTHER role - see App.tsx's own matching
// route-guard changes (and that file's top-of-block note) for the full narrative, the residual
// backend-policy gap for pages whose controller I don't have this session, and the flagged
// assumption about this being the complete StaffRole list.
const NAV_ITEMS_BASE: Omit<NavItem, 'key'>[] = [
  { to: '/dashboard', label: 'Dashboard', icon: '▦' },
  { to: '/jobcards', label: 'Job Cards', icon: '📋', subtitle: 'View and manage all job cards' },
  // 2026-09-18 "here i want after Jobcards this table Servive History From DMSBAPLDATA databse":
  // read-only Service History lookup (search by Chassis No. or Reg No., one box) against
  // DMSBAPLDATA's DMS_ServiceHistory - placed immediately after Job Cards per that instruction.
  { to: '/service-history', label: 'Service History', icon: '🛠️', subtitle: 'Search a vehicle\'s past service visits', roles: ['ServiceAdvisor', 'Technician', 'PartsUser', 'Cashier', 'WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  // 2026-09-19 "i want create 1 sidebar option also in that Labour Master after Service History":
  // import/edit/delete/export labour rate master data (Partwise / Without Partwise) - this is
  // the one DMSBAPLDATA-adjacent page that actually WRITES data, so unlike its read-only siblings
  // it's gated to WorkshopManager and up (pricing data), matching LabourMasterController's own
  // WorkshopManagerUp policy exactly - see App.tsx's RequireRole wrapper on this route.
  { to: '/labour-master', label: 'Labour Master', icon: '🧮', subtitle: 'Import & manage labour rate master data', roles: ['WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  // 2026-09-18 "add in that after jobcards sidebar menu": read-only Vehicle Sale lookup against
  // DMSBAPLDATA's DMS_VehicleSales.
  { to: '/vehicle-sale', label: 'Vehicle Sale', icon: '🚗', subtitle: 'Synced vehicle sale data (DMSBAPLDATA)', roles: ['ServiceAdvisor', 'Technician', 'PartsUser', 'Cashier', 'WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  // { to: '/parts', label: 'Parts & Inventory', icon: '📦', subtitle: 'Stock, DMS parts, suggestions', roles: ['PartsUser', 'WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  // 2026-09-21 "add in sidebar option in Item master page fetch data from C _ItemMaster table from
  // baplfinal databse": read-only browse of BAPL's item catalog (Dealer Price + per-item GST%) -
  // the same source Material Transfer Bill/Repair Bill's Rate/MRP/GST calculation now reads from.
  // Same role floor as Parts & Inventory/Part Upload - it's the same pricing-data audience.
  { to: '/item-master', label: 'Item Master', icon: '🗂️', subtitle: 'BAPL item catalog - Dealer Price & GST% (baplfinal)', roles: ['PartsUser', 'WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  // 2026-09-30 (SECTION 165, "create table this 3 master and link in sidebar manu this 3 master") -
  // the 3 new masters built in SECTION 163 (Job Card Wizard's Job Type -> Service Head -> Priority
  // cascade, the shared Complaint list, and JC/MT/RB numbering prefixes) - see
  // web/src/pages/staff/ServiceMenuMasterPage.tsx / ComplaintMasterPage.tsx / DocPrefixMasterPage.tsx
  // for the full reasoning. Service Menu Master/Complaint Master share Item Master's role floor
  // (master reference data); Prefix Master is HQ-only (document numbering) - see App.tsx's matching
  // RequireRole for each route.
  { to: '/service-menu-master', label: 'Service Menu Master', icon: '🧭', subtitle: 'Job Type -> Service Head -> Priority (Job Card Wizard)', roles: ['WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  { to: '/complaint-master', label: 'Complaint Master', icon: '💬', subtitle: 'Shared complaint list (Job Card Wizard)', roles: ['WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  { to: '/prefix-master', label: 'Prefix Master', icon: '#️⃣', subtitle: 'JC / MT / RB document numbering prefixes', roles: ['CorporateAdmin', 'SystemAdmin'] },
  // 2026-10-02 (SECTION 188) - "Ledger master ... for 3 pages Jobcard, Material Transfer,
  // RepairBill" - Party/Insurance master data (Company/Dealer are ERP-sourced, not this table) -
  // see web/src/pages/staff/LedgerMasterPage.tsx's own doc comment. Same WorkshopManagerUp floor
  // as Service Menu Master/Complaint Master (operational master data, not rare admin config).
  { to: '/ledger-master', label: 'Ledger Master', icon: '📒', subtitle: 'Party & Insurance ledgers (Company/Dealer via ERP)', roles: ['WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  // 2026-09-21 "Part Upload" tab ("new tab add Part Upload using this excel create table and
  // functionality to upload using this excel file for upload") - same role floor as Parts &
  // Inventory above, matching PartUploadController's PartsUserUp/PartsReadUp policies.
  { to: '/part-upload', label: 'Stock Report', icon: '📤', subtitle: 'Import a Stock Summary Detail Report (.xlsx)', roles: ['PartsUser', 'WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  { to: '/bg-spare-parts', label: 'BG Spare Parts', icon: '🧩', subtitle: 'BG spare-parts inward and stock', roles: ['PartsUser', 'WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  // 2026-09-19 "now i want Create Repair Bill and Material Transfer Bill ... Repair Bill tab
  // before Repair Bill Report and Material Transfer Bill before Material Transfer Report" - these
  // two CREATE pages save into JobCardScannerDb's own tables (see RepairBillCreatePage.tsx/
  // MaterialTransferCreatePage.tsx), unlike their read-only DMSBAPLDATA-report siblings right
  // below, so they're gated to ServiceAdvisorUp (same floor as Estimates/JobCard creation) rather
  // than open to every staff role. The two report items just below were relabelled with "Report"
  // (were "Material Transfer"/"Repair Bill") so the two pairs read distinctly in the sidebar - the
  // ROUTES/PAGES those relabelled items point to (MaterialTransferPage.tsx/RepairBillPage.tsx) are
  // completely unchanged, only the nav label text and subtitle wording were touched.
  { to: '/material-transfer-bill', label: 'Material Transfer Bill', icon: '🆕', subtitle: 'Create a material transfer - saves to JobCardScanner', roles: ['ServiceAdvisor', 'WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  // 2026-09-23 - new list page for transfers already saved in JobCardScanner (Draft/Confirmed/
  // Cancelled) - split out of the Material Transfer Bill create page above, mirroring the Repair
  // Bill List entry below.
  //{ to: '/material-transfer-list', label: 'Material Transfer List', icon: '📋', subtitle: 'Saved material transfers (JobCardScanner) - view, edit, Confirm Transfer', roles: ['ServiceAdvisor', 'WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  { to: '/material-transfer', label: 'Material Transfer Report', icon: '🔄', subtitle: 'Synced material transfer docs (DMSBAPLDATA)', roles: ['ServiceAdvisor', 'Technician', 'PartsUser', 'Cashier', 'WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  { to: '/repair-bill-new', label: 'Repair Bill', icon: '🧾', subtitle: 'Create a repair bill - saves to JobCardScanner', roles: ['ServiceAdvisor', 'WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  // 2026-09-23 - new list page for bills already saved in JobCardScanner (Performa/Billed) -
  // split out of the Repair Bill create page above.
  //{ to: '/repair-bill-list', label: 'Repair Bill List', icon: '📋', subtitle: 'Saved repair bills (JobCardScanner) - view, edit, Save as Invoice', roles: ['ServiceAdvisor', 'WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  { to: '/repair-bill', label: 'Repair Bill Report', icon: '📄', subtitle: 'Synced repair bill data (DMSBAPLDATA)', roles: ['ServiceAdvisor', 'Technician', 'PartsUser', 'Cashier', 'WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  // 2026-09-22 "needs to create warenty table in jobcardscanner db for this functionality and add
  // this in our function" - gated the same as Labour Master (WorkshopManagerUp): pricing data.
  //{ to: '/battery-warranty-schemes', label: 'Battery Warranty Schemes', icon: '🔋', subtitle: 'Extended Battery Warranty pricing & coverage by model', roles: ['WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  // 2026-09-22 "this all table add in jobcard db that all functionality need to craete in jc" -
  // global masters (see OemModelsController's own doc comment for why List/Get is
  // WorkshopManagerUp here even though writes are CorporateAdminUp-only server-side).
  // { to: '/oem-models', label: 'OEM Model Master', icon: '🚗', subtitle: 'Shared vehicle model catalog (global, not per-dealer)', roles: ['WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  //{ to: '/oem-model-warranties', label: 'OEM Model Warranty', icon: '🛡️', subtitle: 'Standard manufacturer warranty terms by model', roles: ['WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  { to: '/reports', label: 'Reports & Search', icon: '📊', subtitle: 'Excel & PDF, by date range', roles: ['ServiceAdvisor', 'Technician', 'PartsUser', 'Cashier', 'WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  // 2026-10-17 ("that whole project implement in 1 sidebar option caredesk"): the ONE entry that is the door to BGauss Care Desk - the separate ticketing app (off-road, warranty and spare-part
  // tickets; its own login, users and database) - see web/src/pages/staff/CareDeskPage.tsx and patches/care-desk/README.md. HQ roles only to start with, because Care Desk has its own user list;
  // Admin: Menu Access can widen it later (the key is 'care-desk'). App.tsx's RequireRole for '/care-desk' matches this list.
  { to: '/care-desk', label: 'Care Desk', icon: '🎧', subtitle: 'Fleet ticketing - off-road, warranty & spare-part tickets', roles: ['CorporateAdmin', 'SystemAdmin'] },
  // Employees (2026-09-17): create/edit/delete local dealer logins with Work Area location
  // scoping. Gated to DealerAdmin and up - the same DealerAdminUp floor UsersController's API
  // already enforces - so a dealer's own DealerAdmin can manage their own staff here, distinct
  // from "Admin: Users" below which stays HQ-only for its bulk/sync tools.
  { to: '/employees', label: 'Dealer Employees', icon: '👥', subtitle: 'Add staff, edit Work Area', roles: ['DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  // 2026-09-24 "Technician Employee" - was Supervisor and up (see App.tsx route's own comment for
  // why a plain WorkshopManager did not see this link either). 2026-09-30 (SECTION 162): Supervisor
  // removed per this section's access lock - narrowed to DealerAdmin and up, same floor as Dealer
  // Employees above.
  { to: '/technician-employees', label: 'Technician Employee', icon: '🛠️', subtitle: 'Login-less technician roster for Job Card dropdowns', roles: ['DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  // Restricted to true HQ admins (CorporateAdmin/SystemAdmin) - a dealer's own DealerAdmin login
  // (created by the BAPL bulk import, or WorkshopManager) no longer sees these two links. The
  // routes themselves are guarded to match (see RequireRole in App.tsx), so this isn't just
  // cosmetic - a DealerAdmin/WorkshopManager typing the URL directly is redirected away too.
  { to: '/admin/users', label: 'Admin: Users', icon: '⚙️', subtitle: 'Manage users, roles, Work Area', roles: ['CorporateAdmin', 'SystemAdmin'] },
  { to: '/attendance', label: 'Attendance', icon: '🗓️', subtitle: 'Mark daily staff attendance by dealer', roles: ['ServiceAdvisor', 'WorkshopManager', 'Supervisor', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] },
  { to: '/admin/workflow', label: 'Admin: Workflow', icon: '🔧', subtitle: 'Configure job card stages', roles: ['CorporateAdmin', 'SystemAdmin'] },
  // 2026-09-29 (SECTION 155, "for sidebar menu acces provide page make foe which role which menu
  // wants to shown a every where") - new admin page for the role-override feature this whole
  // block of comments is about. HQ-only, same floor as Admin: Users/Admin: Workflow just above.
  { to: '/admin/menu-access', label: 'Admin: Menu Access', icon: '🔐', subtitle: 'Choose which roles see which sidebar page', roles: ['CorporateAdmin', 'SystemAdmin'] },
]

export const NAV_ITEMS: NavItem[] = NAV_ITEMS_BASE.map((item) => ({ ...item, key: navKeyOf(item.to) }))

/**
 * SECTION 171 (2026-09-30) - "i checkbox select from DealerAdmin only 3 page but all option shown
 * in sidebar as well on dashboard". Root cause: DashboardPage.tsx's own "All Pages" grid was
 * filtering by each NavItem's hardcoded default `roles` directly (`!n.roles || hasRole(...n.roles)`)
 * - it never looked at the Menu Access overrides OR the SECTION 170 per-role "only show checked"
 * mode at all, so SECTION 170 only ever fixed the SIDEBAR; the Dashboard's own grid kept showing
 * every page regardless of what was checked/toggled on the Admin: Menu Access page.
 *
 * Fix: the override-fetch + effectiveRoles + isVisibleForCurrentRole logic that used to live only
 * inside StaffLayout's own component body (added by SECTION 155/170) is pulled out into this
 * exported hook, so DashboardPage.tsx's own "All Pages" grid can call the EXACT same function
 * instead of keeping a second, already-proven-to-drift copy. StaffLayout itself below now just
 * calls this hook too - same fetch, same dependency array, same behavior, just moved so it has one
 * home instead of two.
 */
export function useMenuAccess() {
  const { profile, hasRole } = useStaffAuth()
  const location = useLocation()
  const [menuOverrides, setMenuOverrides] = useState<Record<string, string[]>>({})
  const [roleModes, setRoleModes] = useState<Record<string, boolean>>({})
  // 2026-12-14: true once BOTH Menu Access calls have finished (success or failure) - RequireMenuPage waits for it so a page granted in Menu Access is not bounced before the grant has loaded.
  const [loaded, setLoaded] = useState(false)

  useEffect(() => {
    let pending = 2
    const done = () => { pending -= 1; if (pending <= 0) setLoaded(true) }
    staffApi
      .get<{ navKey: string; roles: string[] }[]>('/api/menu-access')
      .then((res) => {
        const map: Record<string, string[]> = {}
        res.data.forEach((row) => { map[row.navKey] = row.roles })
        setMenuOverrides(map)
      })
      .catch(() => {
        // Fail-open to each item's shipped default roles - never let this one endpoint being
        // down/slow take the whole sidebar/dashboard grid with it.
      })
      .finally(done)
    staffApi
      .get<{ role: string; onlyShowChecked: boolean }[]>('/api/menu-access/role-modes')
      .then((res) => {
        const map: Record<string, boolean> = {}
        res.data.forEach((row) => { map[row.role] = row.onlyShowChecked })
        setRoleModes(map)
      })
      .catch(() => {
        // Fail-open (mode stays false for every role) - same reasoning as the overrides fetch above.
      })
      .finally(done)
  }, [location.pathname])

  /** undefined = every staff role can see this item (matches NAV_ITEMS' own `roles` convention).
   * An override entry that exists but is an EMPTY array also means "everyone" (explicitly cleared
   * by an admin on the Menu Access page) - only a NON-empty override narrows to those roles. No
   * entry at all for this item's key means no override has been saved, so the item's own
   * hardcoded default `roles` still applies exactly as before this feature existed. */
  const effectiveRoles = (item: NavItem): StaffRole[] | undefined => {
    const override = menuOverrides[item.key]
    if (override === undefined) return item.roles
    return override.length > 0 ? (override as StaffRole[]) : undefined
  }

  /** SECTION 174 (2026-09-30) - "where all menu": a SystemAdmin login was switched into SECTION
   * 170's "only show checked" allow-list mode with zero MenuAccessOverride rows explicitly naming
   * SystemAdmin for ANY item. FACT (confirmed by reading isVisibleForCurrentRole below): under
   * allow-list mode an item only shows when effectiveRoles(item) is a non-empty explicit list
   * naming the signed-in role - Dashboard and Admin: Menu Access both ship with no `roles`
   * restriction (undefined = "everyone" under the normal/fail-open rule), which counts for
   * nothing in allow-list mode, so they vanished along with every other item. That's the entire
   * sidebar except the two unconditional elements outside NAV_ITEMS ("All Dealers" header,
   * "Logout" link - see render below) - which is exactly what was reported. Worse: it took down
   * the one page (Admin: Menu Access) that could undo it, leaving only a direct SQL fix as a way
   * back in.
   *
   * FIX: CorporateAdmin and SystemAdmin can now ALWAYS see Dashboard and Admin: Menu Access,
   * regardless of roleModes/menuOverrides - a hardcoded floor under the allow-list feature so
   * these two roles can never fully lock themselves out of the one screen that controls it. This
   * does not change what any OTHER role sees, and an HQ admin can still restrict every OTHER item
   * for their own role if they want to - only these two keys are exempted from allow-list mode. */
  const ALWAYS_VISIBLE_KEYS_FOR_HQ_ADMIN = new Set(['dashboard', 'admin-menu-access'])

  /** SECTION 181 (2026-10-01) - "for captaon role menu page not apply why?": CONFIRMED BUG, traced
   * through the real code. MenuAccessPage.tsx's checkbox grid lets an admin name 'Captain'/
   * 'ViceCaptain' in a page's allowed-roles list - but both branches below used to compare that
   * list only against `profile.role`, the signed-in user's REAL backend Role (the C# StaffRole
   * enum column). 'Captain'/'ViceCaptain' are Designations, not real backend Roles (only 9 values
   * exist in that enum - see EmployeesPage.tsx's DESIGNATIONS doc comment and badgeLabel() above),
   * so `profile.role` can never literally equal 'Captain' for ANY user, including one whose
   * Designation actually is Captain - their Role column holds some other real enum value. That
   * made checking "Captain" in Menu Access a no-op for everyone, every time - nothing to do with
   * MenuAccessPage.tsx's save logic, which was already working correctly.
   *
   * FIX (your choice: match on Designation too, frontend-only - NOT making these real backend
   * Roles): a saved roles list now also counts as matching this user if it names 'Captain'/
   * 'ViceCaptain' AND that's this user's actual Designation (profile.designation, added to
   * CurrentUser/AuthController.Me the same day - see that type's own doc comment). Scoped to
   * EXACTLY these two strings so no other real Role's matching behavior changes at all. */
  const matchesCurrentUser = (roleList: string[]): boolean => {
    if (
      (profile?.designation === 'Captain' || profile?.designation === 'ViceCaptain') &&
      roleList.includes(profile.designation)
    ) {
      return true
    }
    return !!profile?.role && roleList.includes(profile.role)
  }

  /** SECTION 170 - true if this item should show for the CURRENTLY SIGNED-IN user's own role.
   * Normal (non-allow-list) roles keep the exact same fail-open check as before (no restriction, or
   * this role isn't excluded from one). A role in allow-list mode is the opposite: hidden unless an
   * EXPLICIT, saved, non-empty override names this role - see SECTION 180 below for why that is no
   * longer effectiveRoles(item).
   * SECTION 174: except Dashboard/Admin: Menu Access for CorporateAdmin/SystemAdmin - see that
   * section's doc comment just above - which are always visible to those two roles no matter what.
   *
   * SECTION 180 (2026-09-30) ("stiull from sidebar menu not remove in every page there is need to
   * add anything?") - CONFIRMED BUG, traced through the real code: the allow-list branch used to
   * call effectiveRoles(item) first, which falls back to the item's shipped default `roles` array
   * whenever no override has been saved for that item yet. Since almost every NAV_ITEMS_BASE entry
   * already lists 'DealerAdmin' in its default roles (Service History, Vehicle Sale, Labour Master,
   * Item Master, Service Menu Master, Complaint Master, Part Upload, both Report pages, Reports &
   * Search, Employees, Technician Employees, Attendance), turning Role Sidebar Mode ON for
   * DealerAdmin did NOT hide any of those - hasRole(...roles) still passed because DealerAdmin was
   * already baked into that default array, even though nobody explicitly checked that item for
   * DealerAdmin on the Menu Access page. Only items with NO default roles at all (Dashboard, Job
   * Cards) were correctly hidden. That's exactly "still not remove in every page."
   * FIX: while in allow-list mode, the shipped default `roles` is never consulted any more - only
   * an EXPLICIT, saved, non-empty override that names this role counts, read straight off
   * menuOverrides instead of through effectiveRoles' default-fallback. effectiveRoles() itself is
   * UNCHANGED (still used by the normal/non-allow-list branch below, and by DashboardPage.tsx's
   * "All Pages" grid via this same hook). */
  /** SECTION 183 (2026-10-01) - "still shown i hide many option after that": CONFIRMED BUG, traced
   * through UsersController.cs's RoleForDesignation (now pasted). Captain/ViceCaptain aren't in
   * that Designation->Role map at all (only "Mechanic"/"Supervisor" are) - on Create, a
   * Captain-designated employee's Role falls back to EmployeesPage.tsx's hardcoded placeholder
   * ('ServiceAdvisor'); on Update, Role is left COMPLETELY untouched when Designation is set to
   * Captain. So there is NO single real backend Role shared by every Captain/ViceCaptain person -
   * it's arbitrary, whatever that person's Role happened to already be. Keying Role Sidebar Mode
   * off `roleModes[profile.role]` (SECTION 181's old code) could therefore never reliably catch
   * "every Captain" - applyQuickSetup() in MenuAccessPage.tsx sets roleModes['Captain'], but a
   * Captain-designated user's profile.role is never literally 'Captain', so that entry was never
   * even being READ for them - they fell straight to the normal fail-open branch below, where
   * their (arbitrary, leftover) real Role was still allowed on most items, so nothing you
   * unchecked for "Captain" specifically ever removed them from anything.
   *
   * FIX: allow-list mode is now entered separately per IDENTITY (real Role, and - independently -
   * Designation when it's Captain/ViceCaptain), and matching while in that mode uses ONLY the
   * identity key(s) that actually put this user into allow-list mode - NOT also their incidental
   * real Role, which is irrelevant noise for a Captain/ViceCaptain person and would otherwise let
   * them back in through whatever random Role they happen to carry (exactly what was reported).
   * If you separately turn on Role Sidebar Mode for their real Role too, that Role's own checked
   * items are additionally allowed (a deliberate OR, not a replacement). */
  const isVisibleForCurrentRole = (item: NavItem): boolean => {
    if (
      (profile?.role === 'CorporateAdmin' || profile?.role === 'SystemAdmin') &&
      ALWAYS_VISIBLE_KEYS_FOR_HQ_ADMIN.has(item.key)
    ) {
      return true
    }

    const activeAllowListKeys: string[] = []
    if (profile?.role && roleModes[profile.role]) activeAllowListKeys.push(profile.role)
    if (
      (profile?.designation === 'Captain' || profile?.designation === 'ViceCaptain') &&
      roleModes[profile.designation]
    ) {
      activeAllowListKeys.push(profile.designation)
    }

    if (activeAllowListKeys.length > 0) {
      const override = menuOverrides[item.key]
      return !!override && override.length > 0 && activeAllowListKeys.some((key) => override.includes(key))
    }

    const roles = effectiveRoles(item)
    // SECTION 181: hasRole(...roles) still covers every real backend Role, including its existing
    // "Up" semantics for DealerAdmin/CorporateAdmin/SystemAdmin (matchesCurrentUser deliberately
    // does NOT duplicate that - it's a plain membership check) - matchesCurrentUser only adds the
    // Captain/ViceCaptain-by-Designation case on top, it never narrows what already worked.
    return !roles || hasRole(...roles) || matchesCurrentUser(roles)
  }

  return { isVisibleForCurrentRole, loaded }
}

/** Item 5: "add a back button at the start/top of every page". A single button in the topbar,
 * shown on every staff page except the Dashboard (nothing to go "back" to from the app's own
 * home) - resolves to that page's logical parent rather than raw browser history, so it behaves
 * predictably even when a page was opened via a direct link/refresh rather than in-app
 * navigation (where plain browser-back could leave the app entirely). */
function resolveBackTarget(pathname: string): string | null {
  if (pathname === '/dashboard' || pathname === '/') return null
  if (pathname.startsWith('/jobcards')) return pathname === '/jobcards' ? '/dashboard' : '/jobcards'
  return '/dashboard'
}

/** 2026-09-18 topbar redesign: which of the three role-pill/avatar colors (see .role-pill/
 * .avatar-circle in global.css) a StaffRole falls into - not a color per individual role, just a
 * tier, so the avatar/pill stay meaningful at a glance instead of a rainbow of one-off hues. */
function roleTier(role?: StaffRole): 'admin' | 'manager' | 'staff' {
  if (role === 'CorporateAdmin' || role === 'SystemAdmin' || role === 'DealerAdmin') return 'admin'
  if (role === 'WorkshopManager' || role === 'Supervisor') return 'manager'
  return 'staff'
}

/** Up to two initials from a display name (e.g. "Vishal Rankawat" -> "VR", "Vishal" -> "V") for
 * the topbar avatar circle - falls back to "?" for a not-yet-loaded profile. */
function initialsOf(name?: string | null): string {
  if (!name) return '?'
  const parts = name.trim().split(/\s+/).filter(Boolean)
  if (parts.length === 0) return '?'
  return (parts[0][0] + (parts.length > 1 ? parts[parts.length - 1][0] : '')).toUpperCase()
}

/** 2026-10-01 ("so when 'Captain'/'ViceCaptain' this designation people login on his identy
 * navbar show designation"): the role-pill below normally shows this user's real backend Role
 * (profile.role) - but 'Captain'/'ViceCaptain' are NOT real backend StaffRole enum values (only
 * 9 values exist there - see EmployeesPage.tsx's DESIGNATIONS doc comment and the Role-display
 * fix added to that page the same day), so someone with one of these two Designations is actually
 * saved under some OTHER real Role behind the scenes - showing THAT here would be a confusing,
 * wrong "who am I" readout for exactly the two groups who asked for this. For these two
 * Designations only, the pill shows the Designation text itself instead; every other user's pill
 * is completely unchanged (still profile?.role) - this is a REPLACE, not an add-alongside, per
 * your answer.
 *
 * ASSUMPTION, flagged (same caveat as the Work Area block lower in this file): this reads
 * `profile?.designation`, matching the real backend User.Designation field (confirmed via the
 * Models file pasted earlier this session) - but I don't have StaffAuthContext.tsx in this
 * session to confirm the login profile's own TypeScript type actually carries a `designation`
 * field end-to-end (i.e. that whatever endpoint populates `profile` selects User.Designation into
 * the response). If your build reports `designation` does not exist on `profile`, it needs
 * adding there first - tell me the real field name (or paste StaffAuthContext.tsx) and this is a
 * one-line fix. */
/** 2026-11-04 ("if designation is Captain, Vice Captain, Supervisor, Technician then dont show in
 * navbar there role, shown Designation"): the pill shows the Designation instead of the real backend Role.
 *
 * 2026-11-25 ("Captain / ViceCaptain / Technician of that DESIGNATION show in navbar ... but when my Role
 * DealerAdmin then show DealerAdmin ... for other superadmin and corporateadmin navigation mapping dont
 * change"): narrowed to exactly those three designations - Supervisor is no longer swapped in (a Dealer Admin
 * whose Designation is "Supervisor" was shown as SUPERVISOR) - and the three admin roles (DealerAdmin,
 * CorporateAdmin, SystemAdmin) ALWAYS show their Role, whatever Designation is saved on them. So:
 *   - Role DealerAdmin / CorporateAdmin / SystemAdmin -> the Role (unchanged for HQ admins);
 *   - any other Role whose Designation is Captain / ViceCaptain / Technician -> that Designation;
 *   - everyone else -> the Role, as before.
 * Designation matching ignores case and spaces ("Vice Captain", "ViceCaptain", "vice captain" all count); the
 * text shown is the Designation exactly as saved. Display only - the Menu Access / allow-list matching above
 * and the navigation mapping are untouched. */
const DESIGNATIONS_SHOWN_IN_BADGE = new Set(['captain', 'vicecaptain', 'technician'])
const ROLES_ALWAYS_SHOWN_IN_BADGE = new Set<string>(['DealerAdmin', 'CorporateAdmin', 'SystemAdmin'])
function badgeLabel(profile?: { role?: StaffRole; designation?: string | null } | null): string | undefined {
  if (profile?.role && ROLES_ALWAYS_SHOWN_IN_BADGE.has(profile.role)) return profile.role
  const designation = profile?.designation?.trim()
  if (designation && DESIGNATIONS_SHOWN_IN_BADGE.has(designation.replace(/\s+/g, '').toLowerCase())) return designation
  return profile?.role
}

export function StaffLayout() {
  const { profile, hasRole, authMode } = useStaffAuth()
  const { instance } = useMsal()
  const navigate = useNavigate()
  const location = useLocation()
  // 2026-12-19 ("on every page a back button - when I go back it must open the page I was on before"): Back now goes to the page the user ACTUALLY came from (browser history), not always to
  // the Dashboard. React Router's BrowserRouter writes a running position number ("idx") into window.history.state on every navigation. The position when this layout first appeared is
  // remembered; as long as the current position is higher than that, there is an earlier in-app page to return to, so Back = navigate(-1). That also keeps working after the user
  // presses the browser's own Back/Forward. When there is nothing earlier inside the app (page opened by a direct link, a refresh, or straight after sign-in) it falls back to the
  // page's logical parent from resolveBackTarget() below, so Back never drops the user out of the app (for example onto the login page).
  const firstHistoryIdx = useRef<number>(typeof window !== 'undefined' ? ((window.history.state as { idx?: number } | null)?.idx ?? 0) : 0)
  const currentHistoryIdx = (window.history.state as { idx?: number } | null)?.idx ?? 0
  const hasPreviousPage = currentHistoryIdx > firstHistoryIdx.current
  const backTarget: string | null = hasPreviousPage ? 'history' : resolveBackTarget(location.pathname)

  // Sidebar rail/expand state (see .sidebar's own comment in global.css for the full rationale).
  // 2026-09-18: the hamburger button is gone per your request - the sidebar is now always visible
  // as a 64px icon rail, and clicking its own background (handleSidebarClick below) toggles it out
  // to the full 240px labeled panel and back. .main gets a matching "sidebar-open" class so the
  // page content shifts over to make room when expanded.
  const [sidebarOpen, setSidebarOpen] = useState(false)
  const closeSidebar = () => setSidebarOpen(false)

  // Clicking anywhere on the sidebar's own background toggles it open/closed - but a click that
  // actually landed on a nav link or the logout link should just do ITS job (navigate / sign out),
  // not also fight over sidebarOpen, so those are excluded here via closest('a, button').
  const handleSidebarClick = (e: ReactMouseEvent<HTMLElement>) => {
    if ((e.target as HTMLElement).closest('a, button')) return
    setSidebarOpen((v) => !v)
  }

  // Any in-app navigation (nav link click, or a redirect triggered elsewhere) auto-closes the
  // drawer so the user isn't left staring at the menu after picking a page.
  useEffect(() => {
    closeSidebar()
  }, [location.pathname])

  // SECTION 171 (2026-09-30): the override-fetch + effectiveRoles + isVisibleForCurrentRole logic
  // that used to live here (SECTION 155/164/170) now lives in the exported useMenuAccess() hook
  // above, so DashboardPage.tsx's "All Pages" grid can share it instead of drifting out of sync -
  // see that hook's own doc comment for the full history. No behavior change for the sidebar
  // itself: same fetch, same re-fetch-on-navigation dependency, same fail-open fallback.
  const { isVisibleForCurrentRole } = useMenuAccess()

  // Profile menu (topbar): click-to-open, click-anywhere-else-to-close.
  const [profileOpen, setProfileOpen] = useState(false)
  const profileRef = useRef<HTMLDivElement>(null)
  useEffect(() => {
    if (!profileOpen) return
    const onDocClick = (e: MouseEvent) => {
      if (profileRef.current && !profileRef.current.contains(e.target as Node)) setProfileOpen(false)
    }
    document.addEventListener('mousedown', onDocClick)
    return () => document.removeEventListener('mousedown', onDocClick)
  }, [profileOpen])

  // 2026-10-03 ("daily attendance not working") - same wiring gap as checkInAfterLogin() in
  // StaffAuthContext.tsx (see that file's own doc comment): checkOutBeforeLogout() has existed
  // since 2026-09-28 but this is the ONE sign-out path on web (both the sidebar "Logout" link and
  // the footer "Sign out" button below call this same function), so it's the one place that
  // needed the call added. Awaited and placed FIRST, before either logout path runs - "before log
  // out chek out need to do that will update" - but it can never block/break sign-out itself:
  // checkOutBeforeLogout() swallows its own errors (network failure, session already expired,
  // etc.), so this always proceeds to the real logout regardless of whether the checkout call
  // succeeded.
  const signOut = async () => {
    await checkOutBeforeLogout()
    // 2026-10-23 (VAPT DMS-16): the API refuses this token from now on - before the local copy is thrown away (never blocks sign-out)
    await revokeStaffSession()
    if (authMode === 'dealer') {
      dealerLogout()
      navigate('/login', { replace: true })
      window.location.reload() // clears in-memory profile/context state cleanly
    } else {
      instance.logoutRedirect({ postLogoutRedirectUri: window.location.origin })
    }
  }

  return (
    <div className="app-shell">
      {/* 2026-11-04 ("after deploy hard reload web application and clear previous cache"): offers a reload when a new build has been deployed - see AppUpdateBanner.tsx */}
      <AppUpdateBanner />
      <aside className={`sidebar ${sidebarOpen ? 'open' : ''}`} onClick={handleSidebarClick} title={sidebarOpen ? 'Click to collapse' : 'Click to expand'}>
        {/* Collapsed-rail-only monogram (see .sidebar-brand-mark in global.css) - hidden once
            expanded, when the full wordmark below takes over. */}
        <div className="sidebar-brand-mark">JC</div>
        {/* 2026-09-18 "in place of JobCardScanner i want add ... BGauss_Logo.png remove header
            JobCardScanner" - the "JobCardScanner" wordmark (and the emoji sticker placeholder that
            briefly stood in for it) is gone; the real logo now takes its place, shown only in the
            EXPANDED sidebar (same visibility rule the wordmark itself had - see .sidebar-logo in
            global.css). The collapsed-rail monogram above ("JC") is unrelated and untouched. */}
        <img src={bgaussLogo} alt="BGauss" className="sidebar-logo" />
        <p className="sub">{profile?.dealerName ?? 'All Dealers'}</p>
        <nav>
          {/* 2026-09-23 ("in sidebar menu when close and any icon click then this will open that
              also add"): while the sidebar is collapsed (the 64px icon-only rail), clicking a nav
              icon now OPENS the sidebar (expands to the full labeled panel) instead of navigating
              straight away - the first click on any icon just reveals the menu so its label is
              visible; navigation happens (and the drawer auto-collapses again, unchanged from
              before) on a second click once it's already expanded. This is on top of the existing
              click-the-sidebar's-own-background toggle above (handleSidebarClick) - that one is
              unchanged.
              2026-09-29 (SECTION 155): the filter below now checks effectiveRoles(item) - the
              Menu Access override when one is saved, else item's own hardcoded default `roles` -
              instead of reading item.roles directly. 2026-09-30 (SECTION 170): now goes through
              isVisibleForCurrentRole(item) instead, which additionally hides anything not
              explicitly checked when the signed-in user's own role is in "only show checked"
              allow-list mode - see that function's own doc comment. */}
          {NAV_ITEMS.filter(isVisibleForCurrentRole).map((item) => (
            <NavLink
              key={item.to}
              to={item.to}
              className={({ isActive }) => (isActive ? 'active' : '')}
              title={item.label}
              onClick={(e) => {
                if (!sidebarOpen) {
                  e.preventDefault()
                  setSidebarOpen(true)
                  return
                }
                closeSidebar()
              }}
            >
              <span className="nav-icon">{item.icon}</span>
              <span className="nav-label">{item.label}</span>
            </NavLink>
          ))}
        </nav>
        <div className="sidebar-footer">
          <a href="#" className="logout-link" title="Logout" onClick={(e) => { e.preventDefault(); closeSidebar(); signOut() }}>
            <span className="nav-icon">⎋</span>
            <span className="logout-label">Logout</span>
          </a>
        </div>
      </aside>
      <div className={`main ${sidebarOpen ? 'sidebar-open' : ''}`} onClick={() => sidebarOpen && closeSidebar()}>
        <header className="topbar">
          {/* 2026-09-18 "also in navbar add logo" - same BGauss logo as the sidebar, shown here at
              a smaller size since the topbar is a slim 14px-padded bar rather than the sidebar's
              full-height panel (see .topbar-logo in global.css). Placed first so it sits at the
              far left of the bar, ahead of the "← Back" button. */}
          <img src={bgaussLogo} alt="BGauss" className="topbar-logo" />
          {backTarget && (
            <button
              className="btn btn-sm back-btn"
              aria-label="Back to the previous page"
              title="Back to the previous page"
              onClick={(e) => { e.stopPropagation(); if (backTarget === 'history') navigate(-1); else navigate(backTarget) }}
              style={{ marginLeft: 8 }}
            >
              ← Back
            </button>
          )}
          <QuickSearch pages={NAV_ITEMS.filter(isVisibleForCurrentRole)} />
          <div className="profile-menu" ref={profileRef} onClick={(e) => e.stopPropagation()}>
            <button className="profile-trigger" aria-label={`Account menu${profile?.name ? ` for ${profile.name}` : ''}`} onClick={() => setProfileOpen((v) => !v)}>
              {/* 2026-09-18: matched against the BTL reference screenshot's topbar - a solid role
                  pill (see .role-pill's own comment) sits immediately left of the avatar, not
                  tucked under the name, and the avatar uses this user's own saved AvatarColor
                  (User.AvatarColor, already set on every account - see UsersController) when
                  there is one, falling back to a role-tier color only for the rare account with
                  none set. */}
              <span className={`role-pill ${roleTier(profile?.role) !== 'admin' ? `role-pill-${roleTier(profile?.role)}` : ''}`}>{badgeLabel(profile)}</span>
              <div
                className={`avatar-circle tier-${roleTier(profile?.role)}`}
                style={profile?.avatarColor ? { background: profile.avatarColor } : undefined}
              >
                {initialsOf(profile?.name)}
              </div>
              <span className="profile-caret">{profileOpen ? '▲' : '▼'}</span>
            </button>
            {profileOpen && (
              <div className="profile-dropdown">
                <div className="profile-dropdown-header" style={{ display: 'flex', alignItems: 'center', gap: 10 }}>
                  <div
                    className={`avatar-circle tier-${roleTier(profile?.role)}`}
                    style={profile?.avatarColor ? { background: profile.avatarColor } : undefined}
                  >
                    {initialsOf(profile?.name)}
                  </div>
                  <div>
                    <div style={{ fontWeight: 600 }}>{profile?.name}</div>
                    <span className={`role-pill ${roleTier(profile?.role) !== 'admin' ? `role-pill-${roleTier(profile?.role)}` : ''}`} style={{ marginTop: 4 }}>{badgeLabel(profile)}</span>
                  </div>
                </div>
                <dl className="profile-details">
                  <dt>Email</dt>
                  <dd>{profile?.email || '—'}</dd>
                  {profile?.mobile && (<><dt>Mobile</dt><dd>{profile.mobile}</dd></>)}
                  <dt>Dealer</dt>
                  <dd>{profile?.dealerName ?? 'All Dealers (HQ)'}</dd>
                  {/* 2026-09-29 (SECTION 153/155, "which location assign ... not shown in ...
                      navbar") - shows this account's Work Area (User.WorkLocationCodes), the same
                      field PartUploadPage.tsx's own Location dropdown already scopes by. Only
                      rendered when non-empty - an account with no Work Area restriction (the
                      "unrestricted" convention used everywhere else in this app) shows nothing
                      here, same as the optional Mobile row above. INTERPRETATION, flagged: I'm
                      reading this off `profile?.workLocationCodes` - the exact field name/shape
                      your real StaffAuthContext.tsx profile object uses, confirmed earlier this
                      session from PartUploadPage.tsx's own use of the same field - but I don't
                      have StaffAuthContext.tsx itself in this session to double-check its type
                      definition. If your build reports this field doesn't exist on `profile`,
                      tell me the real field name and it's a one-line fix. */}
                  {profile?.workLocationCodes && profile.workLocationCodes.length > 0 && (
                    <>
                      <dt>Work Area</dt>
                      <dd>{profile.workLocationCodes.join(', ')}</dd>
                    </>
                  )}
                  <dt>Sign-in method</dt>
                  <dd>{authMode === 'dealer' ? 'Dealer / Workshop login' : 'Azure AD (Microsoft)'}</dd>
                </dl>
                <button className="btn btn-sm btn-primary" style={{ width: '100%' }} onClick={signOut}>
                  Sign out
                </button>
              </div>
            )}
          </div>
        </header>
        <main className="content">
          <Outlet />
        </main>
      </div>
    </div>
  )
}

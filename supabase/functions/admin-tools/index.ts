import { createClient } from "npm:@supabase/supabase-js@2";

const url = Deno.env.get("SUPABASE_URL")!;
const anon = Deno.env.get("SUPABASE_ANON_KEY")!;
const service = Deno.env.get("SUPABASE_SERVICE_ROLE_KEY")!;
const db = createClient(url, service, { auth: { autoRefreshToken: false, persistSession: false } });
const headers = {
  "Access-Control-Allow-Origin": "*",
  "Access-Control-Allow-Headers": "authorization, apikey, x-client-info, content-type",
  "Access-Control-Allow-Methods": "POST, OPTIONS",
  "Content-Type": "application/json",
};
const out = (status: number, data: Record<string, unknown>) =>
  new Response(JSON.stringify(data), { status, headers });

function clientIp(req: Request): string | null {
  const ip = req.headers.get("cf-connecting-ip") ?? req.headers.get("x-real-ip")
    ?? req.headers.get("x-forwarded-for")?.split(",")[0]?.trim() ?? null;
  return ip && ip.length <= 64 && /^[0-9a-fA-F:.]+$/.test(ip) ? ip : null;
}
async function audit(actor: string, role: string, action: string, target: string | null,
  ip: string | null, details: Record<string, unknown> = {}) {
  const { error } = await db.from("admin_audit_logs").insert({
    actor_user_id: actor, actor_role: role, action, target_user_id: target,
    ip_address: ip, details,
  });
  if (error) throw new Error("Audit write failed.");
}

Deno.serve(async (req: Request) => {
  if (req.method === "OPTIONS") return new Response("ok", { headers });
  if (req.method !== "POST") return out(405, { error: "Method not allowed." });
  let body: Record<string, unknown>;
  try {
    const raw = await req.text();
    if (new TextEncoder().encode(raw).length > 16384) return out(413, { error: "Request too large." });
    body = JSON.parse(raw);
    if (!body || typeof body !== "object" || Array.isArray(body)) throw new Error();
  } catch { return out(400, { error: "Invalid request." }); }

  const action = typeof body.action === "string" ? body.action : "";
  const ip = clientIp(req);

  if (action === "submit_reset_request") {
    const username = typeof body.username === "string" ? body.username.trim().toLowerCase() : "";
    if (!/^[a-z0-9._-]{3,24}$/.test(username)) return out(200, { accepted: true });
    if (ip) {
      const { count, error } = await db.from("password_reset_requests")
        .select("id", { count: "exact", head: true }).eq("request_ip", ip)
        .gte("created_at", new Date(Date.now() - 900000).toISOString());
      if (error) return out(503, { error: "Request could not be submitted." });
      if ((count ?? 0) >= 3) return out(429, { error: "Too many requests." });
    }
    const { data: account } = await db.from("account_usernames").select("user_id")
      .eq("username", username).maybeSingle();
    const { error } = await db.from("password_reset_requests").insert({
      username, user_id: account?.user_id ?? null, request_ip: ip,
    });
    return error ? out(503, { error: "Request could not be submitted." }) : out(200, { accepted: true });
  }

  const authHeader = req.headers.get("authorization") ?? "";
  const token = authHeader.replace(/^Bearer\s+/i, "");
  if (!token || token === authHeader) return out(401, { error: "Authentication required." });
  const callerClient = createClient(url, anon, {
    auth: { autoRefreshToken: false, persistSession: false },
    global: { headers: { Authorization: `Bearer ${token}` } },
  });
  const { data: auth, error: authErr } = await callerClient.auth.getUser(token);
  if (authErr || !auth.user) return out(401, { error: "Invalid session." });
  const caller = auth.user;
  const { data: access, error: accessErr } = await db.from("user_roles")
    .select("role,is_banned").eq("user_id", caller.id).maybeSingle();
  if (accessErr || !access || access.is_banned) return out(403, { error: "Access denied." });

  const isAdmin = access.role === "admin";
  const { data: roleConfig, error: roleConfigError } = await db.from("admin_roles")
    .select("role_key,display_name,description,permissions,is_system")
    .eq("role_key", access.role).maybeSingle();
  if (roleConfigError || !roleConfig) return out(403, { error: "Role configuration not found." });
  const permissions = isAdmin ? {
    "users.view": true, "users.ban": true, "users.unban": true, "users.change_role": true,
    "requests.view": true, "requests.review": true, "requests.issue_temporary_password": true,
    "logs.view": true, "roles.manage": true, "tabs.manage": true,
  } : (roleConfig.permissions ?? {});
  const can = (permission: string) => permissions[permission] === true;

  if (action === "get_my_access") {
    return out(200, {
      user_id: caller.id, role: access.role, role_name: roleConfig.display_name,
      is_banned: access.is_banned, permissions,
    });
  }

  if (action === "heartbeat") {
    const sid = typeof body.session_id === "string" && /^[0-9a-f-]{36}$/i.test(body.session_id)
      ? body.session_id : crypto.randomUUID();
    const { error } = await db.from("user_presence").upsert({
      session_id: sid, user_id: caller.id, last_seen_at: new Date().toISOString(),
      ip_address: ip,
      app_version: typeof body.app_version === "string" ? body.app_version.slice(0, 40) : null,
      device_name: typeof body.device_name === "string" ? body.device_name.slice(0, 100) : null,
    }, { onConflict: "session_id" });
    return error ? out(500, { error: "Presence update failed." }) :
      out(200, { session_id: sid, server_time: new Date().toISOString() });
  }

  if (action === "list_roles" || action === "save_role" || action === "delete_role") {
    if (action === "list_roles") {
      if (!isAdmin && !can("users.change_role")) return out(403, { error: "Permission denied." });
      const { data, error } = await db.from("admin_roles").select("*").order("is_system", { ascending: false }).order("display_name");
      return error ? out(500, { error: "Could not load roles." }) : out(200, { roles: data ?? [] });
    }
    if (!isAdmin) return out(403, { error: "Only admins can create, edit, or delete roles." });
    if (action === "save_role") {
      let roleKey = typeof body.role_key === "string" ? body.role_key.trim().toLowerCase() : "";
      const displayName = typeof body.display_name === "string" ? body.display_name.trim() : "";
      if (!roleKey) roleKey = `custom_${crypto.randomUUID().replaceAll("-", "").slice(0, 12)}`;
      const description = typeof body.description === "string" ? body.description.trim().slice(0, 160) : "";
      const incoming = body.permissions && typeof body.permissions === "object" && !Array.isArray(body.permissions)
        ? body.permissions as Record<string, unknown> : {};
      const allowed = ["users.view","users.ban","users.unban","users.change_role","requests.view",
        "requests.review","requests.issue_temporary_password","logs.view"];
      if ((roleKey !== "moderator" && !/^custom_[a-z0-9_]{2,32}$/.test(roleKey)) || displayName.length < 2 || displayName.length > 32)
        return out(400, { error: "Invalid custom role." });
      const { data: existing } = await db.from("admin_roles").select("is_system").eq("role_key", roleKey).maybeSingle();
      if (roleKey === "user" || roleKey === "admin" || (existing?.is_system && roleKey !== "moderator"))
        return out(403, { error: "This system role cannot be edited." });
      const safePermissions: Record<string, boolean> = {};
      for (const key of allowed) safePermissions[key] = incoming[key] === true;
      const rolePayload = roleKey === "moderator"
        ? { permissions: safePermissions, updated_at: new Date().toISOString() }
        : { role_key: roleKey, display_name: displayName, description,
            permissions: safePermissions, is_system: false, created_by: caller.id,
            updated_at: new Date().toISOString() };
      const { error } = await db.from("admin_roles").upsert(rolePayload, { onConflict: "role_key" });
      if (error) return out(500, { error: "Could not save role." });
      await audit(caller.id, access.role, existing ? "role.updated" : "role.created", null, ip, { role_key: roleKey, display_name: displayName });
      return out(200, { success: true });
    }
    const roleKey = typeof body.role_key === "string" ? body.role_key : "";
    if (!roleKey || roleKey === "user" || roleKey === "admin" || roleKey === "moderator")
      return out(403, { error: "System roles cannot be deleted." });
    const { count, error: usageError } = await db.from("user_roles").select("user_id", { count: "exact", head: true }).eq("role", roleKey);
    if (usageError) return out(500, { error: "Could not verify role usage." });
    if ((count ?? 0) > 0) return out(409, { error: "Reassign users before deleting this role." });
    const { error } = await db.from("admin_roles").delete().eq("role_key", roleKey).eq("is_system", false);
    if (error) return out(500, { error: "Could not delete role." });
    await audit(caller.id, access.role, "role.deleted", null, ip, { role_key: roleKey });
    return out(200, { success: true });
  }


  if (action === "list_tabs") {
    const { data, error } = isAdmin
      ? await db.from("app_tabs").select("*").order("sort_order").order("title")
      : await db.from("app_tabs").select("*").eq("is_published", true)
          .eq("is_enabled", true).order("sort_order").order("title");
    return error ? out(500, { error: "Could not load tabs." }) : out(200, { tabs: data ?? [] });
  }

  if (action === "save_tab") {
    if (!isAdmin) return out(403, { error: "Only administrators can manage tabs." });
    const id = typeof body.id === "string" && /^[0-9a-f-]{36}$/i.test(body.id) ? body.id : null;
    const slug = typeof body.slug === "string" ? body.slug.trim().toLowerCase() : "";
    const title = typeof body.title === "string" ? body.title.trim() : "";
    const icon = typeof body.icon === "string" ? body.icon.trim() : "package";
    const iconPath = typeof body.icon_path === "string" ? body.icon_path : null;
    const description = typeof body.description === "string" ? body.description.trim() : "";
    const sortOrder = Number.isInteger(body.sort_order) ? Number(body.sort_order) : 100;
    const enabled = body.is_enabled !== false;
    const published = body.is_published === true;
    const archivePath = typeof body.archive_path === "string" ? body.archive_path : null;
    const archiveName = typeof body.archive_file_name === "string" ? body.archive_file_name : null;
    const archiveSize = Number.isSafeInteger(body.archive_size_bytes) ? Number(body.archive_size_bytes) : null;
    const archiveVersion = Number.isSafeInteger(body.archive_version) && Number(body.archive_version) >= 0
      ? Number(body.archive_version) : 0;
    if (!/^[a-z0-9][a-z0-9-]{1,39}$/.test(slug) || title.length < 2 || title.length > 48
      || icon.length > 32 || description.length > 240
      || (iconPath !== null && !/^[0-9a-f-]{36}\/icon-[a-zA-Z0-9-]{20,40}\.(png|jpg|jpeg|webp)$/i.test(iconPath))
      || sortOrder < 0 || sortOrder > 10000
      || (archivePath !== null && (!archivePath.endsWith(".zip") || !archiveName || archiveName.length > 120
        || archiveSize === null || archiveSize < 1 || archiveSize > 52428800
        || !/^[0-9a-f-]{36}\/[a-zA-Z0-9._ -]{1,120}\.zip$/i.test(archivePath)))) {
      return out(400, { error: "Invalid tab data." });
    }
    if (archivePath !== null) {
      if (!id || !archivePath.startsWith(`${id}/`))
        return out(400, { error: "Archive path does not belong to this tab." });
      const { data: storedObject, error: objectError } = await db.schema("storage").from("objects")
        .select("name").eq("bucket_id", "app-tab-archives").eq("name", archivePath).maybeSingle();
      if (objectError || !storedObject)
        return out(400, { error: "The ZIP archive must be uploaded before the tab is saved." });
    }
    let previousArchivePath: string | null = null;
    let previousIconPath: string | null = null;
    if (id) {
      const { data: current, error: currentError } = await db.from("app_tabs")
        .select("archive_path,icon_path").eq("id", id).maybeSingle();
      if (currentError || !current) return out(404, { error: "Tab not found." });
      previousArchivePath = current.archive_path;
      previousIconPath = current.icon_path;
    }
    const now = new Date().toISOString();
    const payload = {
      slug, title, icon, icon_path: iconPath, description, sort_order: sortOrder,
      is_enabled: enabled, is_published: published,
      archive_path: archivePath, archive_file_name: archiveName,
      archive_size_bytes: archiveSize, archive_version: archiveVersion,
      updated_by: caller.id, updated_at: now,
      published_at: published ? now : null,
    };
    const result = id
      ? await db.from("app_tabs").update(payload).eq("id", id).select("id").maybeSingle()
      : await db.from("app_tabs").insert({ ...payload, created_by: caller.id }).select("id").single();
    if (result.error || !result.data) {
      if (result.error?.code === "23505") return out(409, { error: "A tab with this identifier already exists." });
      return out(500, { error: "Could not save tab." });
    }
    if (previousArchivePath && previousArchivePath !== archivePath) {
      const { error: cleanupError } = await db.storage.from("app-tab-archives").remove([previousArchivePath]);
      if (cleanupError) console.error("Previous tab archive cleanup failed:", cleanupError.message);
    }
    if (previousIconPath && previousIconPath !== iconPath) {
      const { error: cleanupError } = await db.storage.from("app-tab-archives").remove([previousIconPath]);
      if (cleanupError) console.error("Previous tab icon cleanup failed:", cleanupError.message);
    }
    await audit(caller.id, access.role, id ? "tab.updated" : "tab.created", null, ip,
      { tab_id: result.data.id, slug, title, published, has_archive: !!archivePath, archive_version: archiveVersion });
    return out(200, { success: true, id: result.data.id });
  }

  if (action === "delete_tab") {
    if (!isAdmin) return out(403, { error: "Only administrators can manage tabs." });
    const id = typeof body.id === "string" && /^[0-9a-f-]{36}$/i.test(body.id) ? body.id : "";
    if (!id) return out(400, { error: "Invalid tab identifier." });
    const { data: tab, error: loadError } = await db.from("app_tabs")
      .select("id,slug,archive_path,icon_path").eq("id", id).maybeSingle();
    if (loadError || !tab) return out(404, { error: "Tab not found." });
    const objectsToRemove = [tab.archive_path, tab.icon_path].filter((value): value is string => !!value);
    if (objectsToRemove.length) {
      const { error: removeError } = await db.storage.from("app-tab-archives").remove(objectsToRemove);
      if (removeError) return out(500, { error: "Could not remove tab files." });
    }
    const { error } = await db.from("app_tabs").delete().eq("id", id);
    if (error) return out(500, { error: "Could not delete tab." });
    await audit(caller.id, access.role, "tab.deleted", null, ip, { tab_id: id, slug: tab.slug });
    return out(200, { success: true });
  }

  if (action === "list_users" && !["users.view","users.change_role","users.ban","users.unban"].some(can))
    return out(403, { error: "Permission denied." });

  if (action === "list_users") {
    const { data: page, error } = await db.auth.admin.listUsers({ page: 1, perPage: 1000 });
    if (error) return out(500, { error: "Could not load users." });
    const ids = page.users.map(u => u.id);
    const [r, n, p, profiles] = await Promise.all([
      db.from("user_roles").select("user_id,role,is_banned,ban_reason,banned_at,banned_until,banned_by").in("user_id", ids),
      db.from("account_usernames").select("user_id,username").in("user_id", ids),
      db.from("user_presence").select("user_id,last_seen_at,ip_address,app_version,device_name")
        .in("user_id", ids).order("last_seen_at", { ascending: false }),
      db.from("account_profiles").select("user_id,avatar_path,updated_at").in("user_id", ids),
    ]);
    if (r.error || n.error || p.error || profiles.error)
      return out(500, { error: "Could not load user details." });
    const roles = new Map((r.data ?? []).map(x => [x.user_id, x]));
    const names = new Map((n.data ?? []).map(x => [x.user_id, x.username]));
    const profileMap = new Map((profiles.data ?? []).map(x => [x.user_id, x]));
    const latest = new Map<string, any>();
    for (const row of p.data ?? []) if (!latest.has(row.user_id)) latest.set(row.user_id, row);
    const now = Date.now();
    return out(200, { users: page.users.map(u => {
      const role = roles.get(u.id), seen = latest.get(u.id), last = seen?.last_seen_at ?? null;
      const bannedByProfile = role?.banned_by ? profileMap.get(role.banned_by) : null;
      const bannedByAvatarUrl = bannedByProfile?.avatar_path
        ? `${url}/storage/v1/object/public/avatars/${bannedByProfile.avatar_path}?v=${encodeURIComponent(bannedByProfile.updated_at ?? "")}`
        : null;
      return {
        id: u.id, username: names.get(u.id) ?? u.user_metadata?.username ?? "unknown",
        role: role?.role ?? "user", is_banned: role?.is_banned ?? false,
        ban_reason: role?.ban_reason ?? null, banned_at: role?.banned_at ?? null,
        banned_until: role?.banned_until ?? null, banned_by: role?.banned_by ?? null,
        banned_by_username: role?.banned_by
          ? names.get(role.banned_by) ?? "unknown" : null,
        banned_by_avatar_url: bannedByAvatarUrl,
        online: !!last && now - new Date(last).getTime() < 90000, last_seen_at: last,
        ip_address: seen?.ip_address ?? null, app_version: seen?.app_version ?? null,
        device_name: seen?.device_name ?? null, created_at: u.created_at,
      };
    }) });
  }

  if (action === "set_role") {
    if (!can("users.change_role")) return out(403, { error: "Permission denied." });
    const target = typeof body.user_id === "string" ? body.user_id : "";
    const role = body.role;
    if (!target || target === caller.id || typeof role !== "string")
      return out(400, { error: "Invalid role change." });
    if (role === "admin" && !isAdmin) return out(403, { error: "Only admins can assign the admin role." });
    const { data: old } = await db.from("user_roles").select("role,is_banned").eq("user_id", target).maybeSingle();
    if (!old) return out(404, { error: "User not found." });
    if (old.role === "admin") return out(403, { error: "Administrator accounts are protected." });
    const { data: targetRole } = await db.from("admin_roles").select("role_key").eq("role_key", String(role)).maybeSingle();
    if (!targetRole) return out(400, { error: "Unknown role." });
    if (old.role === "admin" && role !== "admin" && !old.is_banned) {
      const { count } = await db.from("user_roles").select("user_id", { count: "exact", head: true })
        .eq("role", "admin").eq("is_banned", false);
      if ((count ?? 0) <= 1) return out(409, { error: "Cannot remove the last active admin." });
    }
    const { error } = await db.from("user_roles").update({ role, updated_at: new Date().toISOString() }).eq("user_id", target);
    if (error) return out(500, { error: "Role update failed." });
    await audit(caller.id, access.role, "user.role_changed", target, ip, { role });
    return out(200, { success: true });
  }

  if (action === "set_ban") {
    const target = typeof body.user_id === "string" ? body.user_id : "";
    const banned = body.banned === true;
    const reason = typeof body.reason === "string" ? body.reason.trim().slice(0, 500) : "";
    const durationDays = body.duration_days === null || body.duration_days === undefined
      ? null : Number(body.duration_days);
    const blockIp = body.block_ip === true;
    if (!target || target === caller.id) return out(400, { error: "Invalid ban operation." });
    if (banned ? !can("users.ban") : !can("users.unban")) return out(403, { error: "Permission denied." });
    if (banned && (!reason || reason.length < 3)) return out(400, { error: "A ban reason is required." });
    if (banned && durationDays !== null &&
        (!Number.isInteger(durationDays) || durationDays < 1 || durationDays > 36500))
      return out(400, { error: "Ban duration must be between 1 and 36500 days, or null for permanent." });
    const { data: old } = await db.from("user_roles").select("role,is_banned").eq("user_id", target).maybeSingle();
    if (!old) return out(404, { error: "User not found." });
    if (old.role === "admin") return out(403, { error: "Administrator accounts are protected." });
    if (old.role !== "user" && !isAdmin)
      return out(403, { error: "Moderators can only ban or unban regular users." });

    let targetIp: string | null = null;
    if (banned && blockIp) {
      const { data: presence, error: presenceError } = await db.from("user_presence")
        .select("ip_address").eq("user_id", target).not("ip_address", "is", null)
        .order("last_seen_at", { ascending: false }).limit(1).maybeSingle();
      if (presenceError) return out(500, { error: "Could not read the user's last known IP address." });
      targetIp = presence?.ip_address ?? null;
      if (!targetIp) return out(409, { error: "No known IP address is available for this user." });
    }

    const now = new Date();
    const banUntil = banned && durationDays !== null
      ? new Date(now.getTime() + durationDays * 86400000).toISOString() : null;
    const authDuration = !banned ? "none" : durationDays === null ? "876000h" : `${durationDays * 24}h`;
    const { error: authError } = await db.auth.admin.updateUserById(target, { ban_duration: authDuration });
    if (authError) return out(500, { error: "Authentication ban update failed." });

    const { error } = await db.from("user_roles").update({
      is_banned: banned, ban_reason: banned ? reason : null,
      banned_at: banned ? now.toISOString() : null,
      banned_until: banned ? banUntil : null,
      banned_by: banned ? caller.id : null, updated_at: now.toISOString(),
    }).eq("user_id", target);
    if (error) return out(500, { error: "Ban state update failed." });

    const { error: clearIpError } = await db.from("user_ip_bans").delete().eq("user_id", target);
    if (clearIpError) return out(500, { error: "Could not update the user's IP restrictions." });
    if (banned && targetIp) {
      const { error: ipError } = await db.from("user_ip_bans").insert({
        user_id: target, ip_address: targetIp, reason, created_by: caller.id,
        expires_at: banUntil, created_at: now.toISOString(),
      });
      if (ipError) return out(500, { error: "Account was banned, but the IP restriction could not be saved." });
    }

    await audit(caller.id, access.role, banned ? "user.banned" : "user.unbanned", target, ip, {
      reason: banned ? reason : null, duration_days: banned ? durationDays : null,
      banned_until: banned ? banUntil : null, ip_blocked: banned && !!targetIp,
      blocked_ip: banned ? targetIp : null,
    });
    return out(200, { success: true, banned_until: banUntil, ip_blocked: banned && !!targetIp });
  }

  if (action === "list_logs") {
    if (!can("logs.view")) return out(403, { error: "Permission denied." });
    const { data, error } = await db.from("admin_audit_logs").select("*")
      .order("created_at", { ascending: false }).limit(200);
    if (error) return out(500, { error: "Could not load logs." });
    const logs = data ?? [];
    const ids = [...new Set(logs.flatMap(row => [row.actor_user_id, row.target_user_id].filter(Boolean)))];
    const { data: accounts, error: accountError } = ids.length
      ? await db.from("account_usernames").select("user_id,username").in("user_id", ids)
      : { data: [], error: null };
    if (accountError) return out(500, { error: "Could not load log identities." });
    const names = new Map((accounts ?? []).map(row => [row.user_id, row.username]));
    return out(200, { logs: logs.map(row => ({
      ...row,
      actor_username: names.get(row.actor_user_id) ?? "unknown",
      target_username: row.target_user_id ? names.get(row.target_user_id) ?? "unknown" : null,
    })) });
  }
  if (action === "list_reset_requests") {
    if (!can("requests.view") && !can("requests.review")) return out(403, { error: "Permission denied." });
    const { data, error } = await db.from("password_reset_requests").select("*")
      .order("created_at", { ascending: false }).limit(200);
    return error ? out(500, { error: "Could not load requests." }) : out(200, { requests: data ?? [] });
  }
  if (action === "issue_temporary_password") {
    if (!isAdmin || !can("requests.issue_temporary_password")) return out(403, { error: "Only admins can issue temporary passwords." });
    const requestId = typeof body.request_id === "string" ? body.request_id : "";
    if (!requestId) return out(400, { error: "Invalid request." });
    const { data: resetRequest, error: requestError } = await db.from("password_reset_requests")
      .select("id,user_id,username,status").eq("id", requestId).maybeSingle();
    if (requestError || !resetRequest) return out(404, { error: "Request not found." });
    if (resetRequest.status !== "approved" || !resetRequest.user_id)
      return out(409, { error: "Request must be approved and linked to an account first." });

    const { data: target, error: targetError } = await db.auth.admin.getUserById(resetRequest.user_id);
    if (targetError || !target.user) return out(404, { error: "Account not found." });
    const { data: resetTargetRole } = await db.from("user_roles").select("role").eq("user_id", resetRequest.user_id).maybeSingle();
    if (resetTargetRole?.role === "admin") return out(403, { error: "Administrator accounts are protected." });
    if (target.user.banned_until && new Date(target.user.banned_until).getTime() > Date.now())
      return out(409, { error: "Unban the account before issuing a temporary password." });

    // Atomically reserve the approved request before changing credentials.
    // Only one administrator can transition this row from approved to completed.
    const claimedAt = new Date().toISOString();
    const { data: claimed, error: claimError } = await db.from("password_reset_requests").update({
      status: "completed", updated_at: claimedAt, reviewed_at: claimedAt,
      reviewed_by: caller.id, resolution_note: "Temporary password issuance in progress.",
    }).eq("id", requestId).eq("status", "approved").select("id").maybeSingle();
    if (claimError) return out(500, { error: "Could not reserve this recovery request." });
    if (!claimed) return out(409, { error: "This recovery request has already been processed." });

    const random = crypto.getRandomValues(new Uint8Array(24));
    const temporaryPassword = Array.from(random, value => value.toString(16).padStart(2, "0")).join("");
    const appMetadata = { ...(target.user.app_metadata ?? {}), must_change_password: true };
    const { error: passwordError } = await db.auth.admin.updateUserById(resetRequest.user_id, {
      password: temporaryPassword,
      app_metadata: appMetadata,
    });
    if (passwordError) {
      await db.from("password_reset_requests").update({
        status: "approved", updated_at: new Date().toISOString(),
        resolution_note: "Temporary password could not be issued. Administrator may retry.",
      }).eq("id", requestId).eq("status", "completed").eq("reviewed_by", caller.id);
      return out(500, { error: "Could not issue temporary password. The request was returned to approved status." });
    }

    const { error: updateError } = await db.from("password_reset_requests").update({
      updated_at: new Date().toISOString(),
      resolution_note: "Temporary password issued. User must change it after signing in.",
    }).eq("id", requestId).eq("status", "completed").eq("reviewed_by", caller.id);
    if (updateError) return out(500, { error: "Password was changed, but request finalization failed. Check the account before retrying." });
    await audit(caller.id, access.role, "password_reset.temporary_password_issued",
      resetRequest.user_id, ip, { request_id: requestId });
    return out(200, { success: true, username: resetRequest.username, temporary_password: temporaryPassword });
  }

  if (action === "review_reset_request") {
    if (!can("requests.review")) return out(403, { error: "Permission denied." });
    const id = typeof body.request_id === "string" ? body.request_id : "";
    const status = body.status;
    if (!id || !["under_review", "approved", "rejected"].includes(String(status)))
      return out(400, { error: "Invalid request update." });
    const { data: pendingRequest } = await db.from("password_reset_requests").select("user_id").eq("id", id).maybeSingle();
    if (pendingRequest?.user_id) {
      const { data: resetRole } = await db.from("user_roles").select("role").eq("user_id", pendingRequest.user_id).maybeSingle();
      if (resetRole?.role === "admin") return out(403, { error: "Administrator accounts are protected." });
    }
    const { data: updated, error } = await db.from("password_reset_requests").update({
      status, updated_at: new Date().toISOString(), reviewed_at: new Date().toISOString(),
      reviewed_by: caller.id,
      resolution_note: typeof body.note === "string" ? body.note.trim().slice(0, 1000) : null,
    }).eq("id", id).in("status", ["pending", "under_review"])
      .select("id,user_id").maybeSingle();
    if (error) return out(500, { error: "Request update failed." });
    if (!updated) return out(409, { error: "This request has already been resolved or is no longer available." });
    await audit(caller.id, access.role, "password_reset_request.reviewed", updated.user_id, ip, { request_id: id, status });
    return out(200, { success: true });
  }
  return out(400, { error: "Unsupported action." });
});
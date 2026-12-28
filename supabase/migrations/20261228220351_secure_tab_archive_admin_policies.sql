create schema if not exists private;
revoke all on schema private from public, anon;
grant usage on schema private to authenticated;

create or replace function private.is_active_admin()
returns boolean
language sql
stable
security definer
set search_path = ''
as $$
  select coalesce((
    select ur.role = 'admin' and ur.is_banned = false
    from public.user_roles ur
    where ur.user_id = auth.uid()
  ), false);
$$;

revoke all on function private.is_active_admin() from public, anon;
grant execute on function private.is_active_admin() to authenticated;

drop policy if exists "Admins can view all app tabs" on public.app_tabs;
create policy "Admins can view all app tabs"
  on public.app_tabs for select to authenticated
  using ((select private.is_active_admin()));

drop policy if exists "Admins can read tab archives" on storage.objects;
create policy "Admins can read tab archives"
  on storage.objects for select to authenticated
  using (bucket_id = 'app-tab-archives' and (select private.is_active_admin()));

drop policy if exists "Admins can upload tab archives" on storage.objects;
create policy "Admins can upload tab archives"
  on storage.objects for insert to authenticated
  with check (bucket_id = 'app-tab-archives' and (select private.is_active_admin()));

drop policy if exists "Admins can replace tab archives" on storage.objects;
create policy "Admins can replace tab archives"
  on storage.objects for update to authenticated
  using (bucket_id = 'app-tab-archives' and (select private.is_active_admin()))
  with check (bucket_id = 'app-tab-archives' and (select private.is_active_admin()));

drop policy if exists "Admins can delete tab archives" on storage.objects;
create policy "Admins can delete tab archives"
  on storage.objects for delete to authenticated
  using (bucket_id = 'app-tab-archives' and (select private.is_active_admin()));

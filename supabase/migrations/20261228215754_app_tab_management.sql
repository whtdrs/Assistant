create table if not exists public.app_tabs (
  id uuid primary key default gen_random_uuid(),
  slug text not null unique check (slug ~ '^[a-z0-9][a-z0-9-]{1,39}$'),
  title text not null check (char_length(title) between 2 and 48),
  icon text not null default 'package' check (char_length(icon) between 1 and 32),
  description text not null default '' check (char_length(description) <= 240),
  is_enabled boolean not null default true,
  is_published boolean not null default false,
  sort_order integer not null default 100,
  archive_path text,
  archive_file_name text,
  archive_size_bytes bigint check (archive_size_bytes is null or archive_size_bytes >= 0),
  archive_version integer not null default 0 check (archive_version >= 0),
  created_by uuid references auth.users(id) on delete set null,
  updated_by uuid references auth.users(id) on delete set null,
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now(),
  published_at timestamptz,
  constraint app_tabs_archive_metadata_check check (
    (archive_path is null and archive_file_name is null and archive_size_bytes is null)
    or
    (archive_path is not null and archive_file_name is not null and archive_size_bytes is not null)
  )
);

create index if not exists app_tabs_visibility_order_idx
  on public.app_tabs (is_published, is_enabled, sort_order, title);

alter table public.app_tabs enable row level security;

drop policy if exists "Signed-in users can view published app tabs" on public.app_tabs;
create policy "Signed-in users can view published app tabs"
  on public.app_tabs for select to authenticated
  using (is_published = true and is_enabled = true);

drop policy if exists "Admins can view all app tabs" on public.app_tabs;
create policy "Admins can view all app tabs"
  on public.app_tabs for select to authenticated
  using (exists (
    select 1 from public.user_roles ur
    where ur.user_id = (select auth.uid())
      and ur.role = 'admin' and ur.is_banned = false
  ));

grant select on public.app_tabs to authenticated;

insert into storage.buckets (id, name, public, file_size_limit, allowed_mime_types)
values ('app-tab-archives', 'app-tab-archives', false, 104857600,
  array['application/zip','application/x-zip-compressed'])
on conflict (id) do update set
  public = false,
  file_size_limit = 104857600,
  allowed_mime_types = excluded.allowed_mime_types;

drop policy if exists "Signed-in users can download published tab archives" on storage.objects;
create policy "Signed-in users can download published tab archives"
  on storage.objects for select to authenticated
  using (
    bucket_id = 'app-tab-archives'
    and exists (
      select 1 from public.app_tabs t
      where t.archive_path = storage.objects.name
        and t.is_published = true and t.is_enabled = true
    )
  );

drop policy if exists "Admins can read tab archives" on storage.objects;
create policy "Admins can read tab archives"
  on storage.objects for select to authenticated
  using (
    bucket_id = 'app-tab-archives'
    and exists (
      select 1 from public.user_roles ur
      where ur.user_id = (select auth.uid())
        and ur.role = 'admin' and ur.is_banned = false
    )
  );

drop policy if exists "Admins can upload tab archives" on storage.objects;
create policy "Admins can upload tab archives"
  on storage.objects for insert to authenticated
  with check (
    bucket_id = 'app-tab-archives'
    and exists (
      select 1 from public.user_roles ur
      where ur.user_id = (select auth.uid())
        and ur.role = 'admin' and ur.is_banned = false
    )
  );

drop policy if exists "Admins can replace tab archives" on storage.objects;
create policy "Admins can replace tab archives"
  on storage.objects for update to authenticated
  using (
    bucket_id = 'app-tab-archives'
    and exists (
      select 1 from public.user_roles ur
      where ur.user_id = (select auth.uid())
        and ur.role = 'admin' and ur.is_banned = false
    )
  )
  with check (
    bucket_id = 'app-tab-archives'
    and exists (
      select 1 from public.user_roles ur
      where ur.user_id = (select auth.uid())
        and ur.role = 'admin' and ur.is_banned = false
    )
  );

drop policy if exists "Admins can delete tab archives" on storage.objects;
create policy "Admins can delete tab archives"
  on storage.objects for delete to authenticated
  using (
    bucket_id = 'app-tab-archives'
    and exists (
      select 1 from public.user_roles ur
      where ur.user_id = (select auth.uid())
        and ur.role = 'admin' and ur.is_banned = false
    )
  );

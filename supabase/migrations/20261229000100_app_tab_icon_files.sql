alter table public.app_tabs add column if not exists icon_path text;

alter table public.app_tabs drop constraint if exists app_tabs_icon_path_check;
alter table public.app_tabs add constraint app_tabs_icon_path_check
  check (
    icon_path is null
    or icon_path ~ '^[0-9a-f-]{36}/icon-[a-zA-Z0-9-]{20,40}\.(png|jpg|jpeg|webp)$'
  );

update storage.buckets
set allowed_mime_types = array[
  'application/zip',
  'application/x-zip-compressed',
  'image/png',
  'image/jpeg',
  'image/webp'
]
where id = 'app-tab-archives';

drop policy if exists "Signed-in users can download published tab archives" on storage.objects;
create policy "Signed-in users can download published tab archives"
on storage.objects for select to authenticated
using (
  bucket_id = 'app-tab-archives'
  and exists (
    select 1
    from public.app_tabs t
    where (t.archive_path = storage.objects.name or t.icon_path = storage.objects.name)
      and t.is_published = true
      and t.is_enabled = true
  )
);

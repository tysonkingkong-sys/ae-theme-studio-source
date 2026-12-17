-- AE Theme Studio: the Community store on Supabase.
-- Paste this whole file into your project's SQL Editor and press Run. It can be run again safely.
--
-- What it sets up:
--   * a "themes" table that anyone can read and add to, and nobody can change or delete through the app
--   * a public "themes" storage bucket for each theme's pack, cover and preview (16 MB a file at most)
--   * report_theme(): the app's "Report" button; five reports hide a theme until you look at it
-- You stay in charge from the dashboard: set a row's "hidden" to true to take a theme down (or false to
-- bring one back), and delete its folder in Storage > themes to free the space.

create table if not exists public.themes (
  id           uuid primary key default gen_random_uuid(),
  name         text not null check (char_length(name) between 1 and 80),
  author       text check (author is null or char_length(author) <= 60),
  -- Each theme's files sit in a folder of their own, named by 32 hex digits.
  pack_path    text not null check (pack_path ~ '^[0-9a-f]{32}/pack\.aethemepack$'),
  cover_path   text not null check (cover_path ~ '^[0-9a-f]{32}/cover\.jpg$'),
  preview_path text check (preview_path is null or preview_path ~ '^[0-9a-f]{32}/preview\.jpg$'),
  pack_bytes   bigint not null check (pack_bytes between 1 and 16777216),
  created_at   timestamptz not null default now(),
  hidden       boolean not null default false,
  reports      integer not null default 0
);

alter table public.themes enable row level security;

drop policy if exists "anyone can see themes that are not hidden" on public.themes;
create policy "anyone can see themes that are not hidden"
  on public.themes for select to anon, authenticated using (not hidden);

drop policy if exists "anyone can publish a theme" on public.themes;
create policy "anyone can publish a theme"
  on public.themes for insert to anon, authenticated with check (not hidden and reports = 0);

-- The app's key may read the public columns and fill in a new theme's own columns: nothing else.
revoke all on public.themes from anon, authenticated;
grant select (id, name, author, pack_path, cover_path, preview_path, pack_bytes, created_at, hidden)
  on public.themes to anon, authenticated;
grant insert (name, author, pack_path, cover_path, preview_path, pack_bytes)
  on public.themes to anon, authenticated;

create or replace function public.report_theme(theme_id uuid) returns void
  language sql security definer set search_path = public as $$
    update public.themes
       set reports = reports + 1,
           hidden  = hidden or reports + 1 >= 5
     where id = theme_id;
$$;
revoke all on function public.report_theme(uuid) from public;
grant execute on function public.report_theme(uuid) to anon, authenticated;

insert into storage.buckets (id, name, public, file_size_limit, allowed_mime_types)
values ('themes', 'themes', true, 16777216, array['application/zip', 'image/jpeg'])
on conflict (id) do update
  set public = true,
      file_size_limit = excluded.file_size_limit,
      allowed_mime_types = excluded.allowed_mime_types;

drop policy if exists "anyone can add a theme's files" on storage.objects;
create policy "anyone can add a theme's files"
  on storage.objects for insert to anon, authenticated with check (bucket_id = 'themes');

# Connecting the Community section

Published themes need somewhere to live that every copy of the app can reach. The app talks to a
[Supabase](https://supabase.com) project (free to start). Setting it up takes about ten minutes, once.

## Set it up

1. Sign up at supabase.com and create a **New project** (any name; pick the region nearest your users).
2. In the project, open **SQL Editor**, paste all of [`supabase.sql`](supabase.sql), and press **Run**.
3. Press **Connect** at the top of the project. Copy the **Project URL** and the **publishable key** (it
   starts with `sb_publishable_`). Both are also under **Settings > API Keys**.
4. Make a file named `community.json` next to `AeThemeStudio.exe`:

   ```json
   { "kind": "supabase", "url": "https://YOUR-PROJECT.supabase.co", "key": "sb_publishable_YOUR-KEY" }
   ```

5. Start the app. The Library's **Community** section now lists published themes, and the Studio's
   **Publish…** button uploads to it. Ship `community.json` beside the exe so everyone is connected.

The publishable key is the public one meant to be shipped inside apps. What it may do is limited by the
policies in `supabase.sql`: read themes that aren't hidden, add a theme, add files to the `themes` bucket, send a
report. It can't change or delete anything. Never put a **secret key** (`sb_secret_…`) in `community.json`: that
one opens everything. (A project's older "anon" key, a long string starting with `eyJ`, also works, but Supabase
is retiring those in early 2027.)

## Looking after it

- **Take a theme down:** Table Editor > `themes`, set its `hidden` to true. To free its space as well, delete
  its folder under Storage > `themes` (the folder name is the start of its `pack_path`).
- **Reports:** the app's Report button adds one to a theme's `reports`; at five the theme hides itself until
  you set `hidden` back to false.
- **What people can upload:** anyone with the app can publish anything, at once, with no account. Uploads are
  limited to 16 MB and to zip and JPEG files, but nothing checks what the pictures show before they appear.
  Check the table now and then, and remember that themes built from artwork someone else owns (anime, games,
  brands) are published under your project.
- **Room:** the free plan holds 1 GB of files, roughly 150 to 300 themes, and has a monthly download allowance.
  The dashboard's Usage page shows both.

## Trying it without a server

A plain folder works as a store too, for a shared drive or a quick test:

```json
{ "kind": "folder", "path": "D:\\Shared\\AE themes" }
```

# Job Swipe

Swipe through job matches on your phone: right to apply, left to skip. Built for one person and hosted on free tiers.

| Part | What it does | Hosting |
| --- | --- | --- |
| [web](web) | The app (installable on the iPhone home screen, works offline) | GitHub Pages |
| [api](api) | ASP.NET Core API: cards, swipes, results, profile, CVs | Render (Docker) |
| Database | PostgreSQL | Neon |
| Mac agent | Finds and scores jobs, applies to the ones you swiped right in your own Chrome (Claude in Chrome) | your Mac (`job serve`, private repo) |

```
 iPhone ──swipe──► API (Render) + Neon ◄──every minute while on── Mac agent ──► your Chrome ──► job site
        ◄─status──                      cards up, swipes down, results up
```

Applying happens on the Mac on purpose: job sites block automated browsers on servers, and a real browser with
you behind it is the honest way to fill a form. Swipes made while the Mac is off wait in line; the app always opens.

The code is public, the content is not: cards, profile and CVs live only in the database, behind Google sign-in
limited to one account.

## Setup

1. **Neon**: new project → copy the connection string.
2. **Mac**: `job serve setup` → prints a machine key.
3. **Render**: New → Blueprint → this repo. Fill in `ConnectionStrings__Db` (Neon), `Auth__AllowedEmail` (your Google
   address) and `Machine__Key` (from step 2).
4. **GitHub Pages**: Settings → Pages → Source: GitHub Actions. The app is at `https://<user>.github.io/job-swipe/`.
5. **Google sign-in**: the OAuth client in `web/config.js` must list `https://<user>.github.io` as an authorized
   JavaScript origin.
6. **Mac**: `job serve on` (runs at login).

## API configuration

| Variable | Purpose |
| --- | --- |
| `ConnectionStrings__Db` | Neon connection string (`postgresql://…` link or `Host=…;…`) |
| `Google__ClientId` | Google OAuth client id (same as in `web/config.js`) |
| `Auth__AllowedEmail` | The one Google account that may sign in |
| `Machine__Key` | Shared secret for the Mac agent (32+ characters) |
| `Cors__Origins` | The app's origin, e.g. `https://nurpacqiao.github.io` |

## Run locally

```sh
docker run -d --name jobswipe-pg -e POSTGRES_PASSWORD=dev -p 55432:5432 postgres:17-alpine
cd api
ConnectionStrings__Db="Host=127.0.0.1;Port=55432;Username=postgres;Password=dev;Database=postgres" \
Google__ClientId=dev Auth__AllowedEmail=you@example.com Machine__Key=$(openssl rand -hex 32) \
Cors__Origins=http://127.0.0.1:5500 dotnet run
```

# News publisher sign-in

`TayOs.NewsBrowser` is the separate worker that opens an isolated browser window so you can sign in
to a supported publisher yourself. Taylor OS then reads that publisher's subscriber articles with
your session. It never fills in forms, solves CAPTCHAs, or gets around a paywall or access control.
If the publisher doesn't grant access, the article stays excerpt-only.

## Supported publishers

The supported-publisher list is empty by default, and **no real publisher has been validated**.
Publishers appear in the News pane only after you configure them on the web app (`os-web`), for
example in its user secrets:

```json
{
  "News": {
    "Publishers": [
      {
        "Id": "example-news",
        "Name": "Example News",
        "Origin": "https://www.example-news.test",
        "SignInUrl": "https://www.example-news.test/account/sign-in",
        "NavigationOrigins": [ "https://login.example-news.test" ]
      }
    ]
  }
}
```

| Setting | Meaning |
|---|---|
| `Id` | A stable lowercase slug. Saved sessions and article state are keyed by it. |
| `Origin` | The exact HTTPS origin (no path) of the articles. Only URLs on this origin use the session. |
| `SignInUrl` | The sign-in page. It must be on `Origin` or one of `NavigationOrigins`. |
| `NavigationOrigins` | Other HTTPS origins the window may navigate to, such as the publisher's identity provider. |
| `AuthorizedApiUrl` | Instead of `SignInUrl`: the publisher offers an authorized API. The pane links to it and tells you to add its token as article credentials; no browser opens. |

Startup fails if an entry is invalid (for example a non-HTTPS or private origin, a duplicate origin,
or a sign-in page outside the allowed origins).

### Adding publishers in the News pane

You can also add, edit and remove your own publishers under **News → Publishers → Add a publisher**,
without editing configuration or restarting. Each entry has a name, origin, sign-in page and other
sign-in origins, and is checked with the same rules as configured entries; an invalid entry is
rejected with the reason. Entries are saved in PostgreSQL for your account only, so they work on any
host, including Kubernetes, and other owners don't see them. You can have up to 25.

- Configured `News:Publishers` entries are marked **Configured** and can't be changed or removed in
  the pane. You can't add an entry for an origin that's already configured.
- Changing an entry's origin deletes your saved session for it, so sign in again.
- Removing an entry deletes your saved session for it, and its articles go back to feed excerpts.

Adding a publisher doesn't change how sign-in works: you complete every step yourself in the isolated
window, and Taylor OS never solves CAPTCHAs, evades bot checks or gets around paywalls or access
controls.

## Running it

`aspire start` registers the worker as the `news-browser` resource and passes the web app its URL
and a generated shared key (`news-browser-key`). It runs only for local runs because the window
opens on your desktop. The self-hosted Docker deployment doesn't include it, so the pane says
publisher sign-in is unavailable there.

Install a browser once:

```powershell
dotnet build src/TayOs.NewsBrowser/TayOs.NewsBrowser.csproj
pwsh artifacts/bin/TayOs.NewsBrowser/debug/playwright.ps1 install chromium
```

Or use an installed browser with `NewsBrowser:Channel` set to `msedge` or `chrome` on the worker.

## What protects your session

- **Separate process.** The worker holds no database connection or owner data and may reference
  only `TayOs.Core` (a build check enforces this). It accepts requests only with the shared key.
- **Isolated window.** Each attempt is a fresh browser context with no profile, no permissions,
  downloads disabled, service workers blocked and WebSockets closed. It closes when you finish or
  cancel, after 15 minutes, or when you close it. At most four windows are open at once, and at most
  eight requests across all windows are in progress at once (`NewsBrowser:MaxConcurrentRequests`).
- **One outbound policy.** Every request the window makes is checked by `BrowserRequestPolicy` and
  sent by the worker itself through the same public-destination rules as the News fetcher: HTTPS
  only, public addresses only (checked when connecting), no proxy, bounded size, time and count.
  Top-level pages may only load the configured sign-in origins. Attachments are refused. Redirects
  are checked hop by hop. A page redirect is sent back to the browser as a new navigation; after a
  307 or 308 the window submits the same form fields to the new address, so the method and body are
  kept (file uploads aren't). Other requests follow redirects in the worker, which sends cookies only
  to the original origin and updates them from each hop's Set-Cookie. The browser's own network
  stack points at an unreachable proxy, so anything that escapes routing fails.
- **Encrypted per owner and publisher.** When you choose **Finish sign-in**, only cookies valid for
  the publisher's host are kept and saved in PostgreSQL, protected with Data Protection under a
  purpose bound to your owner id, the publisher id and its origin.
- **Fail closed.** Articles are read with the session only on the publisher's exact origin, through
  the hardened `PublicHttpFetcher`. If the publisher asks for sign-in again, Taylor OS stops using
  the session, deletes it, marks its articles **Reconnect** and keeps the excerpts, in the same
  transaction that saves the refresh. When every saved cookie has expired, AI summaries use excerpts
  at once and the next refresh deletes the session, even if no article needs it. Signing out deletes
  the session the same way, and an article read before you signed out or in again is discarded
  rather than saved over that change. If a feed has its own article credentials for the publisher's
  origin, those are used instead, and its articles reconnect those credentials.
- **AI summaries.** Article text read with a publisher session is excluded from remote AI summaries
  until you choose **Allow full article text for AI summaries** for that publisher. Signing in again,
  expiry and sign-out reset that choice.

## Validating a publisher

Automated tests use only synthetic publishers. Before you rely on a real publisher, validate it
yourself with your own subscription, and don't add it to any shared list as "validated" without
doing so:

1. Add the publisher's entry to your user secrets and run `aspire start`.
2. In **News**, follow a feed from that publisher. Choose **Sign in to {Name}** under
   **Publisher sign-in**. Complete every step in the window yourself, including any two-factor or
   CAPTCHA prompt.
3. Choose **Finish sign-in**, then **Refresh feeds**. Subscriber articles should show **Full article**.
   An article you can't read with your subscription should stay excerpt-only.
4. Check AI summaries use excerpts until you allow article text for that publisher.
5. Sign out on the publisher's site (or wait for the session to expire) and refresh. The articles
   should show **Reconnect {Name}** with their excerpts, and the session should be gone.
6. Choose **Reconnect**, sign in again and confirm full articles return. Then choose **Sign out of
   {Name}** and confirm the articles need sign-in again.

If the window can't load a page the publisher needs (for example its identity provider), add that
origin to `NavigationOrigins`. Don't add origins you don't trust with your sign-in.

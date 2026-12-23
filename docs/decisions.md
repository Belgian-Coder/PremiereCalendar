# Decisions

## Any host name is accepted (2026-12-23)

`AllowedHosts` stays `*`: the app must be reachable from the whole home network. Rejected: a list of host names.
Look again when the app is reachable from outside the home network.

## The content security policy keeps unsafe-inline and unsafe-eval (2026-12-23)

The owner chose to keep it. Rejected: tightening it now. Look again when Blazor no longer needs them.

## The SIMKL account connection stays (2026-12-23)

It has no effect until the library sync exists. Rejected: removing it now. Look again when the sync idea is decided.

## Data protection keys live in App_Data/keys (2026-12-23)

So pages left open keep working after an update. The keys protect antiforgery tokens and page state and are readable by the app
user alone. Rejected: keeping them inside the container. Look again if the app gets sign-in.

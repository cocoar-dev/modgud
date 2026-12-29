# An app can require assignment before it gets a token

**Status:** Proposed · **Drafted:** 2026-12-23

## Context

Whoever can sign in to a realm gets a token for every app in it. A user who has nothing to do with an app receives one without roles or permissions, and the app has to turn them away. Many apps create a local account on the first sign-in, so they end up with accounts whose only purpose is to be told "you may not enter".

Modgud already knows who belongs to an app: a group is bound to apps through `BoundTo`, with or without roles. Nothing on the way to a token looked at it.

A client can be linked to several apps (a portal over a blog, a shop and a CRM), so "may this user enter" has no single answer for such a client.

## Decision

### 1. The app decides, off by default

An app can **require assignment** (`ApplicationSettings.Access.RequireAssignment`). Without it, nothing changes: every user of the realm gets a token.

### 2. Assigned means a group that names the app

A user is assigned when a group they belong to, directly or through nested groups, names the app in `BoundTo`. The group needs no roles. Memberships an external provider contributes to the session count.

The `*` binding does **not** count, and realm administrators are no exception. `*` says where a group's roles are active; if it opened apps as well, one convenient binding would undo the restriction for everyone in the group without anyone noticing. An administrator who needs the app joins its group.

### 3. A token covers the apps that let the user in

The apps of a request are those of the requested `resource` values; without any, those of the requested scopes and the APIs they reach; without any of these, all apps the client is linked to.

- **Some let the user in:** the token is issued without the scopes, audiences and `resource_access` blocks of the others. Leaving an empty block would keep the audience, and the API would accept the token.
- **None does:** no token.

### 4. Checked wherever a user gets a token

Browser sign-in, code exchange, refresh, device approval and native grants use the same check. It runs before the second factor is asked for: nobody should set one up for an app they may not enter. The Modgud session is untouched, so other apps keep working.

In the browser Modgud shows the refusal itself, with the choice to use another account or to return to the app, which then receives `access_denied`. With `prompt=none` the app receives the error at once.

Service accounts and positions are not affected. Their access is granted explicitly, by the credential linked to a client and by the terminal's allowed positions.

## Options considered

- **A flag per client.** Rejected: an app usually has several clients, and one forgotten flag would be the way in.
- **Refusing a client of several apps when any app refuses.** Rejected: one missing assignment would lock users out of the whole portal.
- **Requiring a permission instead of an assignment.** Rejected: it needs a role for people who only belong to the app, and the group binding already states the fact.

## Consequences

- An app still decides what a user may do. Modgud only decides whether they get in.
- A client of several apps has to cope with fewer scopes than it asked for. The token response names the granted ones.
- A user assigned later gets the additional app at the next authorize request, not by refreshing: a refresh never widens a grant.
- Withdrawing an assignment stops new tokens. An access token already issued runs until it expires.
- An app with self-registration needs a default group that names it, otherwise people who sign up are refused right away.

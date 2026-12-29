# Groups

Groups are the **organisational layer** in Modgud. They serve two distinct purposes — and you decide per-group which one applies via the **Active in applications** field.

1. **Authorisation grouping.** Members of the group inherit the group's roles in the apps the group is bound to.
2. **Mailing-list / distribution semantics.** Even a group with no roles and no app binding can carry an email address, expand to its members, and be addressed by notification flows.

A user can be a member of any number of groups; a group can be a member of another group (transitive resolution).

![Create group dialog](/screenshots/admin-gruppe-modal.png)

## Why groups?

Roles answer "what may you do"; groups answer "who is this user, organisationally". Splitting the two means you can change a person's department without touching their permissions, or change a permission set without re-onboarding everyone.

The strict path from user to permission is:

```
User → Group(s) → Role(s) → Permission(s)
```

Direct user-to-role or user-to-permission assignments don't exist. Membership-via-group is the sole route.

## Creating a group

Administration → **Groups** → **Create**.

Tabs in the detail dialog:

| Tab | Content |
| --- | --- |
| **General** | Name, description, **Active in applications**, membership mode |
| **Members** | Manual user / sub-group assignment (when membership is Static) |
| **Script** | JsEval membership script (when membership is Auto) |
| **Roles** | Which roles does the group carry? |
| **Effective** | The fully expanded member list |

::: info No row-level ABAC in IAM
Modgud groups deliberately carry no row-level access policies. Whether the user may see a particular row depends on app-specific data the IAM neither owns nor wants to know — that decision lives in the consuming app. See [Concepts → ABAC](../concepts/abac).
:::

### General

- **Name** (unique)
- **Description** (optional)
- **Membership mode**:
  - **Manual** — you maintain members manually on the Members tab
  - **Auto** — membership is computed by a JsEval script over the
    principal directory
- **Active in applications** — *(MultiSelect)* which apps does this group take effect in? See below.

#### Active in applications — the activation switch

A group can have members and roles without taking effect for permissions. The decision is in **Active in applications**:

| Selection | Effect |
| --- | --- |
| **★ All apps (\*)** | Wildcard — the group is active in **every** app. Typical for the realm-admin group. |
| One or more concrete apps | The group only contributes when the requesting app is in this list. |
| **empty** | Group is *dormant* for permission purposes — it counts nowhere. Useful for purely organisational groups like mailing lists ("HR team", "Vienna office"). |

**Access to an app:** if an app [admits only assigned users](./applications#restricting-access), naming it here also lets the group's members sign in to it. **★ All apps (\*)** does not.

**Practical behaviour:** you can temporarily remove an app from the list (e.g. during maintenance) without losing role assignments. Re-adding the app reactivates the group immediately. BoundTo changes never cascade-delete the group's roles.

**Realm-admin groups:** for a group that confers `realm:admin` (through its own roles or a parent group), changing this list is a grant or withdrawal of realm administration for all its members. Only a realm administrator may change it, just as only a realm administrator may change such a group's members. Anyone else gets `403 Group.RealmAdminActivationForbidden`.

**Default for new groups:** empty (dormant). A freshly created group is not active in any app until you explicitly pick one or more apps (or the **★ All apps (\*)** wildcard) here — don't forget this step, or the group's roles will never take effect.

#### Exclude test accounts

Tick **Exclude test accounts** to keep [test accounts](../concepts/test-accounts) out of the group — not added by hand, by a membership script, through a nested group or an external provider. Typical for an app's admin group. Saving with the box ticked is refused while a test account is a direct member; the message names it. Groups that grant Modgud's own administration exclude test accounts anyway.

## Static membership

Tab **Members** shows two listboxes (drag-and-drop): all principals (users + sub-groups) on the left, current members on the right.

Sub-group memberships **are transitive**. If `Vienna Office` contains `Sales-Vienna` which contains user `Max`, Max effectively belongs to all three.

## Auto membership (membership scripts)

Switch the mode to **Auto** to enable the **Script** tab. There you write a JsEval expression that returns `true`/`false` per principal:

```typescript
// Example: "all users with an @acme.com email"
(p) => Type.Is(p, 'person') && p.Email != null && p.Email.endsWith('@acme.com')
```

The script is recompiled and re-evaluated whenever a principal is created or changed (including on external-identity link/unlink). The membership script only sees the fields the IAM itself owns (display name, email, IsActive, linked external identities via `p.ExternalIdentities`, account name, …) — never any app-specific data, since that would couple the IAM to every app's schema. See [Concepts → Auto-Membership](../concepts/auto-membership) for the full field surface (and why sub-collections use `.some(...)`, not `.length`), and [Concepts → ABAC](../concepts/abac) for why row-level ABAC stays out of the IAM.

## Assigning roles

Tab **Roles**: pick the roles the group should carry. A group can hold roles from **multiple apps** simultaneously — but they only contribute in apps where the group's BoundTo matches the role's AppSlug.

> Example: a group `DevOps Team` with `BoundTo: ["acme", "knowledge"]` and roles `[acme-admin, knowledge-author]`. When a `acme` permission lookup runs, only the `acme-admin` role contributes. When a `knowledge` permission lookup runs, only `knowledge-author` does.

## Effective members

Tab **Effective** shows the fully expanded list — direct members plus everyone reached through nested groups, with a "via" hint pointing at the first nested-group hop. Useful for sanity checks before granting a powerful role.

## Cloning a group

To make a near-identical group, right-click it in the list → **Clone**. The Create modal opens pre-filled: members, assigned roles, the membership type (manual or the auto-membership script), email mode and the `BoundTo` app list are all copied; only the **Name** is blank. A cloned auto-group starts without the source's last-evaluation error — it re-evaluates on first save.

## Deleting a group

List → right-click → **Delete**.

::: warning Soft delete
Groups are soft-deleted. Users who were members keep the membership entry technically — but the group contributes nothing any more. To clean up properly, also remove the group from any parent groups first.
:::

## Email & notifications

Groups can carry an email address (Tab General, optional). Notification flows can address `<group-name>@…` and Modgud resolves the recipient list:

- **Shared** mode — mail goes to the group's own address (a shared mailbox, distribution list)
- **Expand to members** mode — mail goes to each member's individual email, recursively across nested groups

Cycle-safe: a group `A` containing `B` containing `A` is detected; expansion stops at the first revisit.

## What happens when a user is in multiple groups?

All rights are **unioned**. If you're in two groups with different roles, you hold the combined permissions. There's no priority between groups.

If two groups bring different `BoundTo` lists, both are evaluated independently — the user is "active" in any app that any of their groups covers.

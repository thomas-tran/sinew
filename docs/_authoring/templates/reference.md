---
title: <Subject> reference
description: <One sentence for search and previews>
type: reference
area: <messaging | durability | transports | security | operations | samples>
verified: <version or commit the page was checked against>
---

<!--
Template for a reference page. Rules: docs/_authoring/STYLE.md ("Reference pages").
Tables only, one row per member, nothing else. Every name, type, default and range must come from the code
(PublicAPI.*.txt, the options class, the metric registration). Add a test or script that fails when a documented
name no longer exists.
Delete this comment and every other comment before publishing.
-->

# <Subject> reference

::: info Status
Checked against the code at <version or commit>. Checked by: <test or script name>.
:::

## <Group, for example Options of `<OptionsType>`>

| Name | Type | Default | Valid range | Effect | Explained in |
|---|---|---|---|---|---|
| `<Name>` | `<type>` | `<default>` | `<range, or "any">` | <one-sentence effect> | [<Concept page>](/guide/<page>) |

## <Group, for example Metrics>

| Name | Unit | Tags | Meaning | Explained in |
|---|---|---|---|---|
| `sinew.<name>` | `<unit>` | `<tag>`, `<tag>` | <meaning> | [<Operations page>](/guide/<page>) |

## <Group, for example Health checks or Diagnostic IDs>

| Name | Severity or status | Raised when | Fix | Explained in |
|---|---|---|---|---|
| `<name>` | <value> | <condition> | <fix> | [<page>](/guide/<page>) |

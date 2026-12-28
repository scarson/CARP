# CARP — Implementation Pitfalls & Review Findings

> **Purpose:** Document implementation traps, design flaws, and corrected decisions that would cause production failures, security vulnerabilities, or data correctness bugs if shipped. This document is the primary code review reference for the CARP codebase.
>
> **Relationship to testing-pitfalls.md:** This document specifies *what* to implement and *why*. `docs/pitfalls/testing-pitfalls.md` specifies *how to verify* those implementations work correctly. They are complementary — cross-references are noted inline.
>
> **Last validated against codebase:** 2026-12-28

---

## How to Use This Document

This document serves three audiences. Start here, then go directly to the section you need.

**If you're implementing code:** Go to the domain section matching your work area. Each entry has a clear *Flaw → Why It Matters → Fix → Lesson* structure. Follow the Fix. The Lesson teaches the generalizable principle so you'll catch the next instance of this pattern.

**If you're reviewing code:** Go to your domain section's **Review Checklist** at the end. Each item is a pass/fail check derived from the pitfalls above it. If a checklist item fails, read the referenced pitfall for context.

**If you're maintaining this document:** Every pitfall discovered during implementation, review, or debugging MUST be added here. See the maintenance sections at the end of this file. Partial updates cause drift.

---

## Table of Contents

<!-- TODO: replace the example rows below with your project's actual domain sections. -->

| § | Section | You're working on... | Entries | Checklist |
|---|---------|---------------------|---------|-----------|
| 1 | [Public Exposure](#section-1-public-exposure) | Anything a stranger can reach: responses, the ledger, visitor identity, backends | PUB-1 – PUB-5 | §1.C |
| 2 | [EXAMPLE-DOMAIN-2](#2-example-domain-2) | TODO — describe what this section covers | PREFIX-1 – PREFIX-N | §2.C |
| — | [Orchestration](#orchestration) | Parallel subagent dispatch and output persistence | ORCH-1 | §Orchestration.C |
| A | [Historical Changelog](#appendix-a-historical-changelog) | Provenance, validation dates, review process meta-observations | — | — |
| B | [Unified Summary Table](#appendix-b-unified-summary-table) | All pitfalls at a glance, with severity and status | — | — |

---

# Section 1: Public Exposure

> **Reader context:** I'm building or reviewing anything a stranger on the internet can reach.
>
> CARP publishes what it does. That is the point of it, and it is why what goes into a crime, and who counts as a visitor, need care.

---

### PUB-1: Response Held in Memory to Inspect It

**The Flaw:** Replacing `Response.Body` with a `MemoryStream`, running the rest of the pipeline, then looking at what was written.

**Why It Matters:** A response that never ends is never sent, so `/crimes/stream` delivers zero bytes and the dashboard's ledger stays empty. Behind a proxy that gives up waiting, the dashboard falls back to synthetic entries, which look real. A response that is large is held whole, so four 300 MB downloads need over 1 GB and the container answers 502 or is killed. Neither shows in a smoke test with small replies.

**The Fix:** Pass writes straight through and remember only whether there were any, as `WatchedBody` in `ErrorPages/Middleware.cs` does. Hold back flushes only while the response is blank and has a case file waiting. YARP completes blank replies with a flush, and that flush would send the blank page.

**The Lesson:** Middleware MUST decide from the status and from whether content was written, never from the content itself.

### PUB-2: Visitor Input Published in the Ledger

**The Flaw:** Building a `CrimeContext` from `Request.Path` and `Request.QueryString`, or copying a path, method, header, or token into `Evidence`. Leaving the `Yarp` log level at `Information`, where it logs every address it forwards to.

**Why It Matters:** `/ledger`, `/honesty`, and `/crimes/stream` are open to everyone. A token in one visitor's query becomes readable by every other, and anyone can write on the dashboard by requesting a path of their choosing.

**The Fix:** `CrimeContext.From` records the route that matched, and the method only if HTTP defines it. Evidence holds values CARP chose, or values matched against a fixed list, as `RecognisedProbes` does. To tie a crime to its request, use `RequestId`, which is never serialized.

**The Lesson:** Before adding an evidence key, ask what a stranger could make it say. `crypto.jwt_alg_none` still records the token's subject, which is one more reason it is off by default.

### PUB-3: Every Visitor Shares the Tunnel's Address

**The Flaw:** Using `Connection.RemoteIpAddress` as a visitor's identity.

**Why It Matters:** Behind a tunnel every connection comes from `cloudflared`, so one busy visitor uses up everyone's limit and all visitors share one captive session. Trusting `CF-Connecting-IP` from anyone is no better: a visitor then claims a new address per request. IPv6 has the same hole, because one household holds 2^64 addresses.

**The Fix:** Key on `Visitor.KeyFor(http)`, which counts an IPv6 /64 as one. `UseForwardedHeaders` restores the address, and only for loopback and the networks in `TrustedProxies`. Anything kept per visitor MUST have a size limit.

**The Lesson:** Identity comes from something the visitor cannot choose.

### PUB-4: An Echoing Backend Publishes the Host's Address

**The Flaw:** Running a public instance with the default backend, `httpbin.org`.

**Why It Matters:** Its `/ip` and `/get` pages return the chain of addresses the request came through. The last one is the host's own internet connection, which a tunnel exists to hide.

**The Fix:** `compose.yaml` runs a local httpbin on a network with no route out. It also lists the response headers a backend may send, because httpbin returns any header it is asked for: `Refresh` sends a visitor elsewhere, and `Set-Cookie` can reach the parent domain.

**The Lesson:** A proxy's backend sees the proxy. Check what it says about its caller, and what it can be made to say, before letting strangers ask.

### PUB-5: Unread Request Bodies Wait in Memory

**The Flaw:** Relying on `MaxRequestBodySize` to bound what a request can cost.

**Why It Matters:** That limit applies when an endpoint reads the body. `/ledger` and `/crimes/stream` never do, so Kestrel's transport keeps up to 1 MB of unread body for as long as each request is open. One visitor, inside every per-minute limit, ran a 256 MB container out of memory.

**The Fix:** `TrafficLimits` sets `SocketTransportOptions.MaxReadBufferSize` to 64 KB and caps requests in flight, per visitor and overall. With every permitted place taken by such a request, CARP uses about 120 MB.

**The Lesson:** Count what a request holds while it is open, not only how many arrive. When testing a limit under load, check that the load reached it: replies that finish instantly never fill the places.

---

### Review Checklist

- [ ] **No middleware buffers a response** — nothing assigns a `MemoryStream` to `Response.Body` (PUB-1)
- [ ] **No crime carries visitor input** — `RequestPath` is the route and each evidence value is chosen by CARP or matched to a list (PUB-2)
- [ ] **Per-visitor state is keyed with `Visitor.KeyFor` and bounded** (PUB-3)
- [ ] **A public instance's backend is local, and its response headers are listed** (PUB-4)
- [ ] **Anything held open is capped per visitor and overall** (PUB-5)

---

# Section 2: EXAMPLE-DOMAIN-2

<!-- TODO: rename, or delete this section if not needed. Duplicate the Section 1 template for each additional domain. -->

TODO.

---

## Orchestration

Pitfalls that arise when a session dispatches parallel subagents and consolidates their output. The canonical rules live in `docs/git-strategy.md` → §Multi-agent coordination → Output persistence. This section is the discovery hook for plan writers who arrive here via the `writing-plans-enhanced` (or equivalent) mandated-read path — it does NOT restate the rules in full.

### ORCH-1: Analysis Dispatches Must Persist Findings Before Returning

**Trigger:** Your plan dispatches parallel subagents (bug hunts, audits, phased analysis, parallel investigations) whose findings would be expensive to regenerate if lost.

**What you need to do:** Every such dispatched subagent MUST write its complete report to a persistent file BEFORE returning; the response message is not the sole record.

**Read the full rule:** `docs/git-strategy.md` → §Multi-agent coordination → Output persistence. That section carries the copy-pasteable prompt block (with `<PERSISTENCE_PATH>` substitution), file-path conventions, orchestrator commit cadence, and the cases where the rule doesn't apply.

**Why this is in implementation-pitfalls:** because the plan-writing skill mandates reading this file, and this rule has to be noticed at plan-write time (when the dispatch prompts are being drafted), not at execution time (when it's too late). The failure mode — orchestrator context compacting mid-consolidation and lossily dropping findings — is predictable and preventable if the plan author builds persistence into the dispatch prompts from the start.

### Review Checklist

- [ ] **Dispatch prompts include the mandatory-persistence block** — copy from `docs/git-strategy.md` §Output persistence; substitute `<PERSISTENCE_PATH>` with a durable per-subagent path (ORCH-1)
- [ ] **Plan specifies exact persistence paths, not "write somewhere useful"** — ambiguous paths default to `/tmp` under pressure, which doesn't survive (ORCH-1)
- [ ] **Orchestrator commits subagent artifacts wave-by-wave** — committed files land on the campaign branch before consolidation begins (ORCH-1)

---

# Appendix A: Historical Changelog

<!-- TODO: Add changelog entries as the document evolves. Format: -->
<!-- ## YYYY-MM-DD — <event> -->
<!-- - Added PREFIX-N (<title>) — <what and why> -->
<!-- - Updated PREFIX-M — <what changed> -->

## 2026-12-28 — Preparing a public instance
- Added PUB-1 – PUB-5, found by running CARP in a memory-limited container and attacking it as a stranger would.

---

# Appendix B: Unified Summary Table

<!-- TODO: One row per pitfall for at-a-glance review. Keep in sync with the sections above. -->

| ID | Title | Severity | Status | Domain |
|----|-------|----------|--------|--------|
| ORCH-1 | Analysis Dispatches Must Persist Findings | HIGH | VALIDATED | Orchestration |
| PUB-1 | Response Held in Memory to Inspect It | CRITICAL | VALIDATED | Public Exposure |
| PUB-2 | Visitor Input Published in the Ledger | CRITICAL | VALIDATED | Public Exposure |
| PUB-3 | Every Visitor Shares the Tunnel's Address | HIGH | VALIDATED | Public Exposure |
| PUB-4 | An Echoing Backend Publishes the Host's Address | CRITICAL | VALIDATED | Public Exposure |
| PUB-5 | Unread Request Bodies Wait in Memory | CRITICAL | VALIDATED | Public Exposure |

Severity levels: `CRITICAL` (production data loss / security), `HIGH` (correctness bug under predictable conditions), `MEDIUM` (correctness bug under edge cases), `LOW` (cleanliness / clarity).

Status values: `VALIDATED` (prescribed fix is implemented and tested), `UNIMPLEMENTED` (pitfall documented but fix not yet in code), `SUPERSEDED` (replaced by another entry or no longer applicable).

---

# Appendix C: Document Maintenance Guide

## When to Update This Document

Update this document when any of the following occur:

| Trigger | Action |
|---------|--------|
| Bug hunt finds a generalizable pattern | Add a pitfall to the appropriate domain section |
| Health review flags a cross-cutting issue | Add or strengthen a pitfall |
| Implementation reveals a prescribed fix was wrong | Update the existing pitfall to match reality — the code is the source of truth |
| Code review catches a pitfall already documented here | Strengthen the entry with the new example |
| A pitfall's prescribed fix is implemented | Update the entry's status in Appendix B |
| A feature is removed or an approach abandoned | Mark the pitfall as SUPERSEDED with a note explaining why |
| testing-pitfalls.md adds a new section | Check if a cross-reference should be added here |

**Do NOT update this document for:**

- One-off implementation bugs that don't generalize to a pattern
- Code style preferences or formatting choices
- Performance optimizations without correctness implications

---

## How to Add a Pitfall

### Step 1: Choose the domain section

If the pitfall spans two domains, place it where the reader is most likely to look when they encounter the bug. Add a "See Also" cross-reference in the other section.

### Step 2: Assign the next ID

IDs are sequential within each section (`AUTH-3`, `DB-12`, etc.). Check the last entry in the section and increment. Use a short prefix that matches the section (2-5 letters, uppercase, descriptive).

### Step 3: Write the entry

**For complex findings** (non-obvious failure mode or architectural fix):

```markdown
### SECTION-N: Title

**The Flaw:** What the code does wrong or what's missing.
**Why It Matters:** The production failure mode — what breaks, for whom, and why it's hard to detect.
**The Fix:** The specific code change or pattern to apply. Include a code example when the fix is non-trivial.
**The Lesson:** The generalizable principle. What should the reader watch for in future code?
```

**For simple findings** (one-line pattern substitution, self-evident why):

```markdown
### SECTION-N: Title
[One paragraph: what's wrong, what to do instead, and why. No code example needed.]
```

**Use the right heuristic:** If an implementing agent could correctly apply the fix from just a one-line description without understanding the failure mode, use the condensed format. If they'd need to understand WHY to apply it correctly, use the full format.

### Step 4: Update the review checklist

Add a checkbox item to the section's review checklist (§X.C) that captures the key check for this pitfall.

### Step 5: Update the Table of Contents

Update the entry count in the TOC table (e.g., `AUTH-1 – AUTH-12` becomes `AUTH-1 – AUTH-13`).

### Step 6: Update the Summary Table

Add a row to Appendix B with the pitfall ID, title, severity, status, and domain.

### Step 7: Check for cross-references

- Does testing-pitfalls.md need a corresponding test guidance entry?
- Does another domain section need a "See Also" pointer?
- Does the same pattern exist elsewhere in the codebase? Grep for other instances.

---

## How to Update an Existing Pitfall

1. **Read the current entry** and understand its intent
2. **Check the code** to see what actually changed
3. **Update the entry** to reflect reality — never preserve a prescription that contradicts the code
4. **Update Appendix B** status if it changed (e.g., `UNIMPLEMENTED` → `VALIDATED`)
5. **Check Appendix A** — add a changelog line noting the update date and reason

---

## How to Mark a Pitfall as Superseded

Do NOT delete pitfall entries. Mark them:

```markdown
### SECTION-N: Title

> **SUPERSEDED (YYYY-MM-DD):** [Reason — e.g., "Feature removed in Phase 12" or "Replaced by SECTION-M which covers the broader pattern"]

[Original content preserved below for historical context]
```

Update Appendix B status to `SUPERSEDED`.

---

## Completeness Checklist

**A pitfall update is not complete until ALL of these are done.** Partial updates are how this document drifts — and a drifted document is worse than no document, because it creates false confidence in protections that don't exist.

- [ ] Entry written in the correct domain section with the correct format
- [ ] Entry has the next sequential ID for its section
- [ ] TOC entry count updated
- [ ] Appendix B summary table row added/updated
- [ ] Review checklist (§X.C) updated with the corresponding check item
- [ ] Cross-references checked: testing-pitfalls.md, other domain sections, See Also block
- [ ] If the pattern could exist elsewhere in the codebase: grepped for other instances
- [ ] Appendix A changelog updated with date and source

**If you skip any of these steps, the next agent to read this document will not find your pitfall.** The TOC is the routing table — without it, your entry is invisible. The summary table is the audit trail — without it, the next health review won't know your finding was addressed.

---

## Voice and Style Reference

This document uses persuasion principles to ensure agents follow critical practices:

- **Authority** for bright-line rules: "MUST", "Never", "Always", "No exceptions"
- **Implementation intentions** for triggers: "When writing a PATCH handler, ALWAYS use pointer types"
- **Social proof via failure modes**: "Without this, the webhook client follows redirects to internal metadata endpoints — every time"
- **Commitment** via checklists: the review checklists at the end of each section

When writing pitfall entries, apply these principles. A pitfall that says "consider using X" will be ignored under pressure. A pitfall that says "MUST use X — without it, Y happens every time" will be followed.

Reference: the `superpowers:writing-skills` skill (or equivalent in your skill library) carries the full persuasion-principles framework if you want to go deeper.

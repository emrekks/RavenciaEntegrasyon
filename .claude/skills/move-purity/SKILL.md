---
name: move-purity
description: Checks that a "pure move / split / extract" commit only moved C# code - compares the code lines of the old and the new files as multisets (comments and blanks dropped) and lists unbraced if/else/loop bodies whose scope may have shifted. Use when reviewing or before committing a refactor that must not change behaviour; CI runs it over every commit titled as a move ("refactor:", "K7: move ...", "Move ...", "(pure move)"; .claude/scripts/move-purity-gate.sh in Validate's ops job), so such a title claims a pure move.
---

# Move purity

```bash
bash .claude/scripts/move-purity.sh --allow-using --allow-decl --allow-partial <commit>            # <commit>^ against <commit>
bash .claude/scripts/move-purity.sh --allow-using --allow-decl <base> <head> --path src/MarketplaceHub.Application/
bash .claude/scripts/move-purity.sh --rename "tenant.TenantId=tenantId" <base> <head> --old a.cs --new b.cs --new c.cs
```

Exit 0: the code lines are the same on both sides under the allowed classes; 1: they differ (the first 40 lines only in the old
side and only in the new side are listed with `file:line`); 2: usage. Allowed classes are explicit flags: `--allow-using`
(using and namespace lines), `--allow-decl` (class/struct/record/interface/enum declaration lines), `--allow-partial` (the word
`partial`), `--rename OLD=NEW` (literal text replaced in the old side, repeatable). Without `--old`/`--new` the files are every
`*.cs` that differs between the two revisions; narrow them with `--path <prefix>`, otherwise a test or a registry that names the
moved files shows up as a difference (which is correct: it changed).

The scope warning lists every unbraced `if / else if / else / for / foreach / while` of the new side with its body and marks
`CHANGED` the heads whose body is not the one the same head had before (a multiset is blind to order, so this is the only place a
shifted scope shows). It never changes the exit code; read each CHANGED line.

## What it can and cannot tell

- It proves "no code line appeared or vanished" for a split, a file move, an extraction of members into another class, a
  `partial` split, and (with `--rename`) a mechanical rename. On the `eb43f8f48` file split it comes out clean (11 files, 2,011 code lines).
- It does NOT prove behaviour. It does not see order, nesting, a line moved under another condition, a changed call target on an
  unchanged line, or text inside a multi-line verbatim string.
- A change that REWRITES lines into calls (for example `x.Status = A; x.Code = B;` into `Transition.Move(x, A, B)`) shows every
  rewritten line as a difference: it narrows a review to those lines and, through the scope warning, to the unbraced heads whose
  body moved, but it cannot judge whether the new call is equivalent. On the invoice-state door (`c9175c7cc` to `1b350aed2`) it listed
  144 old and 106 new lines, and among 32 CHANGED unbraced heads the provider-refusal line whose error code had become conditional
  (fixed by `c359a4e16`). So it points at the place; the judgement and the characterization test stay with the reviewer.
- Use it on the commit that claims to be a move; keep the characterization tests in the commit before it (the move commit then
  has no test change).

## Titles: only a pure move may be called a move

Validate's `move-purity-gate.sh` checks every new commit whose subject explicitly claims a pure move and fails the push when the
commit is not pure. A subject claims it when it starts with `refactor:` / `refactor(scope):` or contains `(pure move)`:
`refactor: ...`, `refactor(K7): move ...`, `Split X into stages (pure move)`. Since 19 Dec 2026 the plain word is no claim
(`Move ...`, `K7: move ...` are not checked): in a week two of four failures were "move" in its ordinary sense. On a branch the
gate checks every commit since the merge base with main, the same commits the push to main checks.

- A commit that moves code AND changes any line (a new constructor or field, a call routed through the new class, a wrapped or
  renamed line, a split method's new signature and call) is not a pure move: do not title it as one. Say what it does:
  `Break X out of Y and wire it`, `Re-home X in Y`, `Split X into stages` (without "(pure move)").
- Better still, make it two commits: the pure move first (titled `refactor: ...`, passes the gate; `partial` and `using static`
  keep the callers unchanged), then the wiring under its own title.
- On 13 Dec 2026 a dry run of the gate over the day's history (`90085834c..7700d33c9`) checked 10 such commits and found all 10
  impure (K7/K8 slices, the worker and invoice draft moves, five method splits titled "(pure move)"): every one rewired as it
  moved. They stay on main (a push to main only checks its own `before..sha`), but the same titles fail from now on.

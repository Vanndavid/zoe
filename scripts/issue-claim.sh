#!/usr/bin/env bash
# Claim, renew, release or inspect a GitHub issue so that two people or agents
# never work on the same one. See CONTRIBUTING.md -> "Claiming an issue".
#
#   scripts/issue-claim.sh list
#   scripts/issue-claim.sh status  <issue>
#   scripts/issue-claim.sh claim   <issue> [--as <name>] [--force]   (re-run to renew)
#   scripts/issue-claim.sh release <issue> [--as <name>] [--force]
#
# A claim is a marked comment plus the `in-progress` label and an assignee.
# The comment is the source of truth: the earliest live claim since the last
# release wins, so two agents claiming at once can't both go ahead.
# A claim not renewed for ZOE_CLAIM_STALE_HOURS (default 4) is stale and can be
# taken over.
#
# Name yourself with --as or ZOE_AGENT_NAME (for example "claude-code 7aec2ce7"
# or "antigravity issue-13 worker"). Every agent needs a different name.
set -euo pipefail

LABEL="in-progress"
STALE_HOURS="${ZOE_CLAIM_STALE_HOURS:-4}"
CLAIM_MARK="<!-- zoe-claim -->"
RELEASE_MARK="<!-- zoe-release -->"

die() { echo "issue-claim: $*" >&2; exit 1; }

usage() {
  sed -n '2,18p' "$0" | sed 's/^# \{0,1\}//'
  exit 2
}

now_epoch() { date -u +%s; }
to_epoch() { date -u -d "$1" +%s; }

# Reads the issue's claim and release comments into EVENTS, one per line, oldest
# first: <createdAt> <TAB> claim|release <TAB> <name>. Call it in the main shell
# (not in a pipe or $(...)) so a failed read stops the script instead of looking
# like a free issue.
EVENTS=""
load_events() {
  EVENTS=$(gh issue view "$1" --json comments --jq '
    .comments[]
    | select((.body | contains("<!-- zoe-claim -->")) or (.body | contains("<!-- zoe-release -->")))
    | [ .createdAt,
        (if (.body | contains("<!-- zoe-claim -->")) then "claim" else "release" end),
        ((.body | capture("by `(?<n>[^`]+)`").n) // "unknown") ]
    | @tsv') || die "couldn't read the comments on #$1. Is gh signed in and online? Treat the issue as claimed until you can check."
}

# Prints "<first claim> <TAB> <latest renewal> <TAB> <name>" for every claim in
# EVENTS not yet released, earliest first claim first. A release ends only the
# named claim.
open_claims() {
  printf '%s\n' "$EVENTS" | awk -F'\t' '
    NF < 3 { next }
    $2 == "release" { delete first[$3]; delete last[$3]; next }
    $2 == "claim" { if (!($3 in first)) first[$3] = $1; last[$3] = $1 }
    END { for (name in first) print first[name] "\t" last[name] "\t" name }
  ' | sort
}

# Prints "<name> <TAB> <latest renewal>" for the current holder in EVENTS, or
# nothing when the issue is free. The holder is the earliest claim that isn't stale.
current_holder() {
  local cutoff=$(( $(now_epoch) - STALE_HOURS * 3600 ))
  open_claims | while IFS=$'\t' read -r first last name; do
    if [ "$(to_epoch "$last")" -ge "$cutoff" ]; then
      printf '%s\t%s\n' "$name" "$last"
      break
    fi
  done
}

age_text() {
  local secs=$(( $(now_epoch) - $(to_epoch "$1") ))
  printf '%dh%02dm ago' $(( secs / 3600 )) $(( secs % 3600 / 60 ))
}

ensure_label() {
  gh label create "$LABEL" --color FBCA04 \
    --description "Claimed: someone is working on this (see CONTRIBUTING.md)" >/dev/null 2>&1 || true
}

cmd_status() {
  local issue="$1" holder name at
  load_events "$issue"
  holder=$(current_holder)
  if [ -z "$holder" ]; then
    echo "#$issue is free."
    return 0
  fi
  IFS=$'\t' read -r name at <<<"$holder"
  echo "#$issue is claimed by \"$name\" (last renewed $(age_text "$at"), stale after ${STALE_HOURS}h)."
  return 1
}

cmd_list() {
  local numbers n
  numbers=$(gh issue list --state open --label "$LABEL" --limit 100 --json number --jq '.[].number') ||
    die "couldn't list issues. Is gh signed in and online?"
  if [ -z "$numbers" ]; then
    echo "No issues are claimed."
    return 0
  fi
  for n in $numbers; do
    cmd_status "$n" || true
  done
}

cmd_claim() {
  local issue="$1" me="$2" force="$3" state holder name at takeover=""
  state=$(gh issue view "$issue" --json state --jq .state) || die "couldn't read #$issue."
  [ "$state" = "OPEN" ] || die "#$issue is $state; nothing to claim."

  load_events "$issue"
  holder=$(current_holder)
  if [ -n "$holder" ]; then
    IFS=$'\t' read -r name at <<<"$holder"
    if [ "$name" != "$me" ] && [ "$force" != "1" ]; then
      die "#$issue is already claimed by \"$name\" (last renewed $(age_text "$at")). Pick another issue, or pass --force if you know that claim is dead."
    fi
  else
    # Mention a stale claim we are taking over, so the history is readable.
    local first stale
    while IFS=$'\t' read -r first at stale; do
      [ -n "$stale" ] && [ "$stale" != "$me" ] &&
        takeover="$takeover Taking over a stale claim by \`$stale\` (last renewed $(age_text "$at"))."
    done < <(open_claims)
  fi

  ensure_label
  gh issue comment "$issue" --body "$CLAIM_MARK
🔒 **Claimed** by \`$me\` at $(date -u +%Y-%m-%dT%H:%M:%SZ).$takeover
Other agents: please pick a different issue. This claim goes stale if not renewed within ${STALE_HOURS}h. Release it with \`scripts/issue-claim.sh release $issue\`." >/dev/null
  gh issue edit "$issue" --add-label "$LABEL" --add-assignee "@me" >/dev/null

  # Race check: if someone else's claim landed first, back off.
  load_events "$issue"
  holder=$(current_holder)
  IFS=$'\t' read -r name at <<<"$holder"
  if [ "$name" != "$me" ] && [ "$force" != "1" ]; then
    gh issue comment "$issue" --body "$RELEASE_MARK
🔓 **Released**: claim by \`$me\` withdrawn because \`$name\` claimed it first." >/dev/null
    die "lost the race for #$issue to \"$name\". Pick another issue."
  fi
  gh api --method PATCH "repos/{owner}/{repo}/issues/$issue" -f status="In progress" >/dev/null 2>&1 || true
  echo "Claimed #$issue as \"$me\"."
}

cmd_release() {
  local issue="$1" me="$2" force="$3" holder name at whose
  whose="$me"
  # Your own open claim is always yours to end. Ending someone else's needs --force.
  load_events "$issue"
  if ! open_claims | cut -f3 | grep -qxF -- "$me"; then
    holder=$(current_holder)
    if [ -n "$holder" ]; then
      IFS=$'\t' read -r name at <<<"$holder"
      [ "$force" = "1" ] || die "#$issue is claimed by \"$name\", not \"$me\". Pass --force to release it anyway."
      whose="$name"
    fi
  fi
  gh issue comment "$issue" --body "$RELEASE_MARK
🔓 **Released**: claim by \`$whose\` ended at $(date -u +%Y-%m-%dT%H:%M:%SZ) (by \`$me\`)." >/dev/null
  load_events "$issue"
  if [ -z "$(current_holder)" ]; then
    gh issue edit "$issue" --remove-label "$LABEL" --remove-assignee "@me" >/dev/null 2>&1 || true
    gh api --method PATCH "repos/{owner}/{repo}/issues/$issue" -f status="Backlog" >/dev/null 2>&1 || true
  fi
  echo "Released #$issue."
}

[ $# -ge 1 ] || usage
command="$1"; shift
issue=""; me="${ZOE_AGENT_NAME:-$(whoami)@$(hostname)}"; force=0
while [ $# -gt 0 ]; do
  case "$1" in
    --as) [ $# -ge 2 ] || die "--as needs a name"; me="$2"; shift 2 ;;
    --force) force=1; shift ;;
    -h|--help) usage ;;
    *) [ -z "$issue" ] || die "unexpected argument: $1"; issue="${1#\#}"; shift ;;
  esac
done
case "$me" in *'`'*) die "names can't contain backticks" ;; esac

case "$command" in
  list) cmd_list ;;
  status) [ -n "$issue" ] || usage; cmd_status "$issue" ;;
  claim) [ -n "$issue" ] || usage; cmd_claim "$issue" "$me" "$force" ;;
  release) [ -n "$issue" ] || usage; cmd_release "$issue" "$me" "$force" ;;
  *) usage ;;
esac

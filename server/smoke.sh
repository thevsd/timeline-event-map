#!/usr/bin/env bash
# End-to-end check of the auth flow against a running server: ./smoke.sh [base-url]
# Takes about 2 minutes: filling an account to Limits:TimelinesPerUser waits out the save rate limit.
# Uses up the login budget for this IP at the end (by design): that times it out, longer if run again soon after
# (the Throttle section of appsettings.json). Restart the server to reset it.
set -euo pipefail
BASE=${1:-http://localhost:5137}; B=$BASE/api/auth
# How hard a captcha is before this run times the network out; checked against the one after at the end.
maxnumber() { curl -s "$BASE/api/auth/challenge" | sed -E 's/.*"maxnumber":([0-9]+).*/\1/'; }
EASY=$(maxnumber)
T=$(mktemp -d); trap 'rm -rf "$T"' EXIT
U="smoke$RANDOM$RANDOM"; P1="smoke-pass-$RANDOM-one"; P2="smoke-pass-$RANDOM-two"

# call METHOD PATH EXPECTED_STATUS [JSON]  -> body in $T/body
call() {
  local s; s=$(curl -s -o "$T/body" -w '%{http_code}' -b "$T/jar" -c "$T/jar" -X "$1" "$B$2" \
    ${4:+-H 'Content-Type: application/json' -d "$4"})
  [[ $s == "$3" ]] || { echo "FAIL $1 $2: expected $3, got $s: $(cat "$T/body")"; exit 1; }
  echo "ok   $1 $2 -> $s"
}
# A fresh solved captcha; every signup, login and recover needs one.
cap() { bash "$(dirname "$0")/solve-altcha.sh" "$BASE"; }

[[ $(curl -s "$BASE/health") == Healthy ]] || { echo "FAIL: GET /health is not Healthy"; exit 1; }
echo "ok   GET /health -> Healthy"
call GET  /me 401
call POST /signup 400 "{\"username\":\"$U\",\"password\":\"password123\",\"altcha\":\"$(cap)\"}"
grep -q CommonPassword "$T/body"
call POST /signup 200 "{\"username\":\"$U\",\"password\":\"$P1\",\"altcha\":\"$(cap)\"}"
CODE=$(sed -E 's/.*"recoveryCode":"([^"]+)".*/\1/' "$T/body")
call GET  /me 200
call POST /logout 204
call GET  /me 401
call POST /login 401 "{\"username\":\"$U\",\"password\":\"wrong-password\",\"altcha\":\"$(cap)\"}"
call POST /login 200 "{\"username\":\"$U\",\"password\":\"$P1\",\"altcha\":\"$(cap)\"}"
call POST /recover 401 "{\"username\":\"$U\",\"recoveryCode\":\"AAAA-AAAA-AAAA-AAAA\",\"newPassword\":\"$P2\",\"altcha\":\"$(cap)\"}"
# Typed sloppily on purpose: lowercase, no dashes.
LOOSE=$(echo "$CODE" | tr -d - | tr A-Z a-z)
call POST /recover 200 "{\"username\":\"$U\",\"recoveryCode\":\"$LOOSE\",\"newPassword\":\"$P2\",\"altcha\":\"$(cap)\"}"
grep -q recoveryCode "$T/body"
call POST /recover 401 "{\"username\":\"$U\",\"recoveryCode\":\"$CODE\",\"newPassword\":\"$P1\",\"altcha\":\"$(cap)\"}"
call POST /login 401 "{\"username\":\"$U\",\"password\":\"$P1\",\"altcha\":\"$(cap)\"}"
call POST /login 200 "{\"username\":\"$U\",\"password\":\"$P2\",\"altcha\":\"$(cap)\"}"

# Timelines, signed in as $U.
B=$BASE/api/timelines
idof() { sed -E 's/.*"id":"([^"]+)".*/\1/' "$T/body"; }
call GET  / 200
grep -qx '\[\]' "$T/body"
call POST / 400 '{"title":"no events list"}'
call POST / 200 '{"title":"First","events":[]}'
ID1=$(idof)
call POST / 200 '{"title":"  ","events":[]}'
grep -q '"title":"Untitled timeline"' "$T/body"
ID2=$(idof)
# Newest first.
call GET  / 200
[[ $(grep -o '"id":"[^"]*"' "$T/body" | head -1) == "\"id\":\"$ID2\"" ]] || { echo "FAIL: newest is not first"; exit 1; }
# Saves (POST and PUT, even refused ones): SaveBurst at once, then one per SaveRefill (Throttle in appsettings.json).
# Three are spent above; spend the rest, see the next one refused, wait for one to come back.
CFG="$(dirname "$0")/appsettings.json"
BURST=$(grep -o '"SaveBurst": *[0-9]*' "$CFG" | grep -o '[0-9]*$')
IFS=: read -r H M SEC <<< "$(grep -o '"SaveRefill": *"[^"]*"' "$CFG" | grep -o '[0-9:]*"$' | tr -d '"')"
REFILL=$((10#$H * 3600 + 10#$M * 60 + 10#$SEC))
for ((i = 3; i < BURST; i++)); do call PUT "/$ID1" 200 '{"title":"First, edited","events":[]}'; done
call PUT  "/$ID1" 429 '{"title":"First, edited","events":[]}'
sleep "$REFILL"
call PUT  "/$ID1" 200 '{"title":"First, edited","events":[]}'
call PATCH "/$ID1" 200 '{"title":"Renamed"}'
call GET  "/$ID1" 200
grep -q '"Renamed"' "$T/body"
call PATCH "/$ID1" 200 '{"pinned":true}'
grep -q '"pinned":true' "$T/body"
grep -q '"title":"Renamed"' "$T/body" || { echo "FAIL: pinning changed the title"; exit 1; }
# The PUT above spent the token that came back; wait for another so this POST reaches the size check.
sleep "$REFILL"
# The text cap is Limits:TimelineTextBytes in appsettings.json.
MAX=$(grep -o '"TimelineTextBytes": *[0-9]*' "$(dirname "$0")/appsettings.json" | grep -o '[0-9]*$')
S=$(head -c $((MAX + 1)) /dev/zero | tr '\0' ' ' | curl -s -o /dev/null -w '%{http_code}' -b "$T/jar" -X POST "$B/" -H 'Content-Type: application/json' --data-binary @-)
[[ $S == 413 ]] || { echo "FAIL: $MAX + 1 bytes got $S, expected 413"; exit 1; }
echo "ok   POST / over $MAX bytes -> 413"
# Timelines per account: Limits:TimelinesPerUser. Two are saved; save up to the cap (waiting out the save limit),
# then one more is refused, and saving over one still works.
CAP=$(grep -o '"TimelinesPerUser": *[0-9]*' "$CFG" | grep -o '[0-9]*$')
for ((n = 2; n < CAP; n++)); do
  until s=$(curl -s -o "$T/body" -w '%{http_code}' -b "$T/jar" -X POST "$B/" -H 'Content-Type: application/json'     -d '{"title":"Filler","events":[]}'); [[ $s != 429 ]]; do sleep "$REFILL"; done
  [[ $s == 200 ]] || { echo "FAIL POST /: timeline $((n + 1)) of $CAP got $s: $(cat "$T/body")"; exit 1; }
done
echo "ok   POST / up to $CAP timelines -> 200"
sleep "$REFILL"
call POST / 409 '{"title":"One too many","events":[]}'
grep -q 'the most an account can keep' "$T/body"
sleep "$REFILL"
call PUT  "/$ID1" 200 '{"title":"Renamed","events":[]}'
call DELETE "/$ID2" 204
call GET  "/$ID2" 404
# Someone else sees none of them, and cannot touch them.
B=$BASE/api/auth
call POST /logout 204
call POST /signup 200 "{\"username\":\"${U}b\",\"password\":\"$P1\",\"altcha\":\"$(cap)\"}"
B=$BASE/api/timelines
call GET  "/$ID1" 404
call PUT  "/$ID1" 404 '{"title":"Taken","events":[]}'
call PATCH "/$ID1" 404 '{"pinned":false}'
call DELETE "/$ID1" 404
call GET  / 200
grep -qx '\[\]' "$T/body"
B=$BASE/api/auth
call POST /logout 204
B=$BASE/api/timelines
call GET  / 401
B=$BASE/api/auth

# Captcha: missing, garbage and replayed ones are refused before anything else is looked at.
call POST /signup 400 "{\"username\":\"$U\",\"password\":\"$P2\"}"
grep -q CaptchaFailed "$T/body"
call POST /recover 400 "{\"username\":\"$U\",\"recoveryCode\":\"$CODE\",\"newPassword\":\"$P1\",\"altcha\":\"bm90IGEgY2FwdGNoYQ==\"}"
grep -q CaptchaFailed "$T/body"
USED=$(cap)
call POST /login 200 "{\"username\":\"$U\",\"password\":\"$P2\",\"altcha\":\"$USED\"}"
call POST /login 400 "{\"username\":\"$U\",\"password\":\"$P2\",\"altcha\":\"$USED\"}"
grep -q CaptchaFailed "$T/body"

# Sign in until this network is timed out. How many it takes is the server's Throttle setting, which the unit
# tests check; here only that it happens. The cap of 100 only stops a broken throttle from looping forever.
for ((n = 1; ; n++)); do
  s=$(curl -s -o "$T/body" -w '%{http_code}' -b "$T/jar" -c "$T/jar" -X POST "$B/login" -H 'Content-Type: application/json' \
    -d "{\"username\":\"$U\",\"password\":\"$P2\",\"altcha\":\"$(cap)\"}")
  [[ $s == 429 ]] && break
  [[ $s == 200 && $n -lt 100 ]] || { echo "FAIL POST /login: expected 200 until 429, got $s on try $n: $(cat "$T/body")"; exit 1; }
done
echo "ok   POST /login -> 429 on try $n"
# Now that this network has been timed out, its captchas come from the harder range.
HARD=$(maxnumber)
(( HARD > EASY )) || { echo "FAIL: challenge did not get harder ($EASY, then $HARD)"; exit 1; }
echo "ok   GET /challenge -> harder ($EASY, then $HARD)"
echo "all good"

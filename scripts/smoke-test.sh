#!/usr/bin/env bash
# End-to-end check of Compass in Loopback mode (no network, no certificates):
#   1. onboard a seller and a buyer customer
#   2. seller sends an invoice to the buyer (JSON)
#   3. buyer receives it (inbox + invoice.received webhook)
#   4. buyer acknowledges it → a DBNAlliance Receipt Acknowledgement goes back to the seller
#   5. an invalid envelope from the "network" is rejected with a Message Level Response
#
# Start Compass first:  dotnet run --project src/Compass.Api
# Then:                 ./scripts/smoke-test.sh [base-url]
# Requires curl and jq.
set -euo pipefail

BASE="${1:-http://localhost:5080}"
ADMIN="${COMPASS_ADMIN_KEY:-dev-admin-key-change-me}"
GATEWAY="${COMPASS_GATEWAY_TOKEN:-dev-gateway-token-change-me}"
SINK="$BASE/dev/webhook-sink"
HERE="$(cd "$(dirname "$0")" && pwd)"
SUFFIX="$RANDOM$RANDOM"

say()  { printf '\n\033[1m== %s\033[0m\n' "$*"; }
fail() { printf '\033[31mFAIL: %s\033[0m\n' "$*"; exit 1; }
ok()   { printf '\033[32mOK\033[0m   %s\n' "$*"; }

wait_for() { # wait_for <description> <command producing "true">
  for _ in $(seq 1 30); do
    if [ "$(eval "$2")" = "true" ]; then ok "$1"; return 0; fi
    sleep 1
  done
  fail "$1 (timed out)"
}

say "Health"
curl -fsS "$BASE/health" >/dev/null && ok "Compass is up at $BASE"

say "Onboard customers (admin API)"
SELLER_PID="US:EIN::22446${SUFFIX:0:4}"
BUYER_PID="GLN::99775544${SUFFIX:0:5}"
SELLER=$(curl -fsS -X POST "$BASE/api/v1/admin/customers" -H "X-Admin-Key: $ADMIN" -H 'Content-Type: application/json' \
  -d "{\"name\":\"Gadgets R Us, Inc.\",\"participantId\":\"$SELLER_PID\",\"webhookUrl\":\"$SINK\"}")
BUYER=$(curl -fsS -X POST "$BASE/api/v1/admin/customers" -H "X-Admin-Key: $ADMIN" -H 'Content-Type: application/json' \
  -d "{\"name\":\"ACME Corp.\",\"participantId\":\"$BUYER_PID\",\"webhookUrl\":\"$SINK\"}")
SELLER_KEY=$(jq -r .apiKey <<<"$SELLER"); BUYER_KEY=$(jq -r .apiKey <<<"$BUYER")
ok "seller $(jq -r .customer.id <<<"$SELLER") ($SELLER_PID)"
ok "buyer  $(jq -r .customer.id <<<"$BUYER") ($BUYER_PID)"

say "Seller previews and sends an invoice"
REQUEST=$(jq --arg r "$BUYER_PID" --arg n "INV-$SUFFIX" '.receiverId=$r | .invoice.invoiceNumber=$n' "$HERE/../samples/send-invoice.json")
PREVIEW=$(curl -fsS -X POST "$BASE/api/v1/invoices/preview" -H "X-Api-Key: $SELLER_KEY" -H 'Content-Type: application/json' -d "$REQUEST")
[ "$(jq -r '.invoice.totals.payableAmount == 176.5' <<<"$PREVIEW")" = "true" ] || fail "unexpected payable amount: $(jq -c .invoice.totals <<<"$PREVIEW")"
ok "preview totals: $(jq -c .invoice.totals <<<"$PREVIEW")"

SENT=$(curl -fsS -X POST "$BASE/api/v1/invoices" -H "X-Api-Key: $SELLER_KEY" -H 'Content-Type: application/json' \
  -H "Idempotency-Key: smoke-$SUFFIX" -d "$REQUEST")
OUT_ID=$(jq -r .id <<<"$SENT")
ok "accepted as $OUT_ID (status $(jq -r .status <<<"$SENT"))"

AGAIN=$(curl -fsS -X POST "$BASE/api/v1/invoices" -H "X-Api-Key: $SELLER_KEY" -H 'Content-Type: application/json' \
  -H "Idempotency-Key: smoke-$SUFFIX" -d "$REQUEST")
[ "$(jq -r .id <<<"$AGAIN")" = "$OUT_ID" ] && ok "idempotency key returns the same message"

wait_for "outbound status is Sent" \
  "curl -fsS '$BASE/api/v1/outbound/$OUT_ID' -H 'X-Api-Key: $SELLER_KEY' | jq '.status==\"Sent\"'"

say "Buyer receives it"
wait_for "invoice is in the buyer's inbox" \
  "curl -fsS '$BASE/api/v1/inbox' -H 'X-Api-Key: $BUYER_KEY' | jq 'any(.[]; .documentNumber==\"INV-$SUFFIX\")'"
IN_ID=$(curl -fsS "$BASE/api/v1/inbox" -H "X-Api-Key: $BUYER_KEY" | jq -r ".[] | select(.documentNumber==\"INV-$SUFFIX\") | .id")
INVOICE=$(curl -fsS "$BASE/api/v1/inbox/$IN_ID/invoice" -H "X-Api-Key: $BUYER_KEY")
ok "received invoice from $(jq -r .seller.identifier <<<"$INVOICE"), payable $(jq -r .totals.payableAmount <<<"$INVOICE") $(jq -r .currency <<<"$INVOICE")"
wait_for "invoice.received webhook delivered" \
  "curl -fsS '$SINK' | jq 'any(.[]; .eventType==\"invoice.received\" and .body.data.documentNumber==\"INV-$SUFFIX\")'"
wait_for "document.sent webhook delivered to the seller" \
  "curl -fsS '$SINK' | jq 'any(.[]; .eventType==\"document.sent\" and .body.data.outboundId==\"$OUT_ID\")'"

say "Buyer acknowledges → Receipt Acknowledgement to the seller"
curl -fsS -X POST "$BASE/api/v1/inbox/$IN_ID/ack" -H "X-Api-Key: $BUYER_KEY" -H 'Content-Type: application/json' -d '{}' >/dev/null
wait_for "seller got document.acknowledged" \
  "curl -fsS '$SINK' | jq 'any(.[]; .eventType==\"document.acknowledged\" and .body.data.outboundId==\"$OUT_ID\")'"

say "Network webhook: invalid envelope is answered with a Message Level Response"
BAD=$(curl -fsS -X POST "$BASE/api/v1/network/inbound" -H "X-Gateway-Token: $GATEWAY" -H 'Content-Type: application/xml' \
  -H 'X-AS4-Message-Id: smoke-as4-'"$SUFFIX" -H 'X-Sending-Access-Point: US:EIN::000000000' --data-binary '<not-xhe/>')
[ "$(jq -r .accepted <<<"$BAD")" = "false" ] && ok "rejected: $(jq -r '.errors[0].reasonCode + " " + .errors[0].description' <<<"$BAD")"
[ "$(jq -r .messageLevelResponseId <<<"$BAD")" != "null" ] && ok "MLR queued: $(jq -r .messageLevelResponseId <<<"$BAD")"

say "Auth"
code=$(curl -s -o /dev/null -w '%{http_code}' "$BASE/api/v1/outbound" -H 'X-Api-Key: wrong')
[ "$code" = "401" ] && ok "wrong API key → 401"
code=$(curl -s -o /dev/null -w '%{http_code}' "$BASE/api/v1/outbound/$OUT_ID" -H "X-Api-Key: $BUYER_KEY")
[ "$code" = "404" ] && ok "a customer cannot see another customer's messages"

printf '\n\033[32mSmoke test passed.\033[0m\n'

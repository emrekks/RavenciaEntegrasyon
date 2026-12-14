# syntax=docker/dockerfile:1.7
FROM node:26.15.0-alpine@sha256:86e5f875d14818ce8131f24a3e8936c20694140045b8f03b645e60534852424e AS web
WORKDIR /web
COPY src/MarketplaceHub.Web/package.json src/MarketplaceHub.Web/package-lock.json ./
# npm retries a failed registry fetch itself (fetch-retries), so a transient network fault does not fail the build.
RUN npm install --global --fetch-retries=5 --fetch-retry-mintimeout=5000 npm@11.12.1 \
 && npm ci --ignore-scripts --fetch-retries=5 --fetch-retry-mintimeout=5000
COPY src/MarketplaceHub.Web/ ./
RUN npm run build

FROM caddy:2.11.9@sha256:4851e54a46b206517c574821bb5cc67f170d2156041e9fbc4c9193b45e84a75b
# brotli-libs 1.2.0 in the base image: CVE-2026-111497 (see Dockerfile.production).
RUN for i in 1 2 3; do apk upgrade --no-cache brotli-libs && exit 0; sleep $((i * 10)); done; exit 1
COPY deploy/caddy/Caddyfile /etc/caddy/Caddyfile
RUN caddy adapt --config /etc/caddy/Caddyfile --adapter caddyfile >/dev/null
COPY --from=web /web/dist /srv

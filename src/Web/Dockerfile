# Web UI + reverse proxy. Build context: src/Web
#   docker build -t config-server-web src/Web [--build-arg VITE_API_BASE_URL=/]
FROM node:22-alpine AS build
WORKDIR /app
COPY package.json package-lock.json ./
RUN npm ci
COPY . .
# "/" = same origin (the nginx below proxies /api, /config and /idp). Real env vars win over any .env file.
ARG VITE_API_BASE_URL=/
ENV VITE_API_BASE_URL=${VITE_API_BASE_URL}
RUN npm run build

# Unprivileged nginx: non-root (uid 101), listens on 8080, renders /etc/nginx/templates/*.template at start.
FROM nginxinc/nginx-unprivileged:1.28-alpine
# API_UPSTREAM (host:port of the API, default config-server-api:8080) and IDP_UPSTREAM (only for the demo): see the script.
ENV NGINX_ENVSUBST_FILTER=_UPSTREAM$
COPY --chmod=0755 nginx/15-upstreams.envsh /docker-entrypoint.d/15-upstreams.envsh
COPY nginx/default.conf.template /etc/nginx/templates/default.conf.template
COPY nginx/security-headers.conf nginx/proxy.conf /etc/nginx/snippets/
COPY --from=build /app/dist /usr/share/nginx/html
EXPOSE 8080
HEALTHCHECK --interval=15s --timeout=3s --start-period=5s --retries=3 \
  CMD wget -qO- http://127.0.0.1:8080/nginx-health || exit 1

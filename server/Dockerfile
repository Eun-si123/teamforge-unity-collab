FROM node:24-alpine@sha256:da569d43a16b0fb87cfd57abdbf55e8bf7175a19683ebca4328bbddb68061a4c

WORKDIR /app
COPY server/package.json server/package-lock.json ./
RUN npm ci --omit=dev --ignore-scripts
COPY server/src ./server/src
COPY project-peer/src ./project-peer/src
COPY server/LICENSE server/THIRD_PARTY_NOTICES.md ./

ENV TEAMFORGE_HOST=0.0.0.0
ENV TEAMFORGE_PORT=5080
EXPOSE 5080

USER node
HEALTHCHECK --interval=30s --timeout=3s --start-period=5s --retries=3 \
  CMD node -e "const p=process.env.TEAMFORGE_PORT||'5080';const h=process.env.TEAMFORGE_HEALTH_PATH||'/health';fetch('http://127.0.0.1:'+p+h).then(r=>{if(!r.ok)process.exit(1)}).catch(()=>process.exit(1))"

CMD ["node", "server/src/index.mjs"]

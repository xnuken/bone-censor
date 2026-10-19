# Build from the relay folder: docker build -f server/Dockerfile -t bonecensor-relay .
FROM node:22-alpine

WORKDIR /app
COPY package.json core.js ./
COPY server/server.js server/

RUN mkdir /data && chown node:node /data
USER node

ENV PORT=8080 DATA_DIR=/data
EXPOSE 8080
VOLUME /data
CMD ["node", "server/server.js"]

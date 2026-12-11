# Node runs the TypeScript as it is: no build step. Needs @purrnet/functions from npm (package.json).
FROM node:24-slim
WORKDIR /app
COPY package.json package-lock.json ./
RUN npm ci --omit=dev
COPY src src
ENV PORT=8080 NODE_ENV=production
EXPOSE 8080
# Runs as the image's non-root user.
USER node
CMD ["node", "src/main.ts"]

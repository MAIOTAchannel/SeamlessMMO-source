# Keep the running C++ Progress binary while updating its reward catalog.
FROM ghcr.io/maiotachannel/seamless-cpp-progress@sha256:9bdd4e68b80a1aa4e93b5865b9b1c37a69ac61541ca7f408a81363f9b8db61d5
COPY backend/gateway/ProgressServer/reward-catalog.json /app/reward-catalog.json

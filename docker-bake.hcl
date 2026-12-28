# backend 4 サーバーの arm64 イメージ定義（backend-cicd の build job が 1 回の bake で並列ビルドする）。
# dockerfile は context からの相対パス。TAG は CI がコミット SHA を渡す。
#   TAG=<sha> docker buildx bake --builder seamless-ci --push
variable "IMAGE_PREFIX" {
  default = "ghcr.io/maiotachannel"
}

variable "TAG" {
  default = "dev"
}

function "server_tags" {
  params = [image]
  result = ["${IMAGE_PREFIX}/${image}:latest", "${IMAGE_PREFIX}/${image}:${TAG}"]
}

group "default" {
  targets = ["seamless-auth", "seamless-gateway", "seamless-progress", "seamless-zonemanager"]
}

target "_server" {
  platforms = ["linux/arm64"]
}

target "seamless-auth" {
  inherits   = ["_server"]
  context    = "."
  dockerfile = "backend/gateway/AuthServer/Dockerfile"
  tags       = server_tags("seamless-auth")
}

target "seamless-gateway" {
  inherits   = ["_server"]
  context    = "."
  dockerfile = "backend/gateway/GatewayServer/Dockerfile"
  tags       = server_tags("seamless-gateway")
}

target "seamless-progress" {
  inherits   = ["_server"]
  context    = "."
  dockerfile = "backend/gateway/ProgressServer/Dockerfile"
  tags       = server_tags("seamless-progress")
}

target "seamless-zonemanager" {
  inherits   = ["_server"]
  context    = "."
  dockerfile = "backend/gateway/ZoneManagerServer/Dockerfile"
  tags       = server_tags("seamless-zonemanager")
}

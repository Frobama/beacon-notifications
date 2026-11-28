CONTRACTS_URL ?= https://github.com/Frobama/beacon-contracts.git
CONTRACTS_TAG ?= v0.2.0

.PHONY: proto test build run docker
proto: ## Genera los stubs desde beacon-contracts
	buf generate "$(CONTRACTS_URL)#tag=$(CONTRACTS_TAG)" --template buf.gen.yaml

test: proto
	dotnet test Beacon.Notifications.sln -c Release --collect:"XPlat Code Coverage"

build: proto
	dotnet build Beacon.Notifications.sln -c Release

run: proto
	dotnet run --project src/Beacon.Notifications/Beacon.Notifications.csproj

docker: proto
	docker build -t beacon-notifications:local .

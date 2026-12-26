# Uma única etapa de build para os quatro serviços; cada imagem final leva só o seu.
FROM mcr.microsoft.com/dotnet/sdk:10.0-noble@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
WORKDIR /source
# A auditoria de pacotes é do CI. Aqui, um alerta novo impediria quem clonou de subir o projeto.
ENV NuGetAudit=false

COPY global.json NuGet.config Directory.Build.props Directory.Packages.props ./
COPY src/Contracts/Contracts.csproj src/Contracts/packages.lock.json src/Contracts/
COPY src/ServiceDefaults/ServiceDefaults.csproj src/ServiceDefaults/packages.lock.json src/ServiceDefaults/
COPY src/Orders/Orders.csproj src/Orders/packages.lock.json src/Orders/
COPY src/Inventory/Inventory.csproj src/Inventory/packages.lock.json src/Inventory/
COPY src/Payments/Payments.csproj src/Payments/packages.lock.json src/Payments/
COPY src/FakeGateway/FakeGateway.csproj src/FakeGateway/packages.lock.json src/FakeGateway/
RUN for service in Orders Inventory Payments FakeGateway; do \
      dotnet restore "src/$service" --locked-mode || exit 1; \
    done

COPY src/ src/

# Em produção o Wolverine não compila handlers em execução: usa o código gerado aqui.
# A geração lê a configuração, mas não conecta; os valores abaixo só precisam existir.
RUN export DOTNET_ENVIRONMENT=Development Database__Host=build Messaging__Host=build \
      Messaging__Username=build Messaging__Password=build; \
    for service in Orders Inventory Payments; do \
      dotnet run --project "src/$service" -c Release --no-restore -- codegen write || exit 1; \
    done

RUN for service in Orders Inventory Payments FakeGateway; do \
      dotnet publish "src/$service" -c Release --no-restore -o "/publish/$service" /p:UseAppHost=false || exit 1; \
    done

# Imagem "chiseled": sem shell nem gerenciador de pacotes, com usuário sem root.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled@sha256:b0d2fb5222beaf8dd6501192a8cafbef42a04fcfcc72602ecd4c4e756aacc2fb AS runtime
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID

FROM runtime AS orders
COPY --from=build /publish/Orders .
ENTRYPOINT ["dotnet", "OrderSaga.Orders.dll"]

FROM runtime AS inventory
COPY --from=build /publish/Inventory .
ENTRYPOINT ["dotnet", "OrderSaga.Inventory.dll"]

FROM runtime AS payments
COPY --from=build /publish/Payments .
ENTRYPOINT ["dotnet", "OrderSaga.Payments.dll"]

FROM runtime AS fake-gateway
COPY --from=build /publish/FakeGateway .
ENTRYPOINT ["dotnet", "OrderSaga.FakeGateway.dll"]

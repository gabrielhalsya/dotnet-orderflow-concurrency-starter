FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy project files and restore
COPY ["src/Oms.Domain/Oms.Domain.csproj", "src/Oms.Domain/"]
COPY ["src/Oms.Application/Oms.Application.csproj", "src/Oms.Application/"]
COPY ["src/Oms.Infrastructure/Oms.Infrastructure.csproj", "src/Oms.Infrastructure/"]
COPY ["src/Oms.Api/Oms.Api.csproj", "src/Oms.Api/"]

RUN dotnet restore "src/Oms.Api/Oms.Api.csproj"

# Copy source and publish
COPY . .
WORKDIR "/src/src/Oms.Api"
RUN dotnet publish "Oms.Api.csproj" -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:5000
USER $APP_UID

EXPOSE 5000

ENTRYPOINT ["dotnet", "Oms.Api.dll"]

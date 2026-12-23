FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy project files and restore
COPY ["src/Oms.Domain/Oms.Domain.csproj", "src/Oms.Domain/"]
COPY ["src/Oms.Application/Oms.Application.csproj", "src/Oms.Application/"]
COPY ["src/Oms.UI.Components/Oms.UI.Components.csproj", "src/Oms.UI.Components/"]
COPY ["src/Oms.UI.Web/Oms.UI.Web.csproj", "src/Oms.UI.Web/"]

RUN dotnet restore "src/Oms.UI.Web/Oms.UI.Web.csproj"

# Copy source and publish
COPY . .
WORKDIR "/src/src/Oms.UI.Web"
RUN dotnet publish "Oms.UI.Web.csproj" -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:5001
USER $APP_UID

EXPOSE 5001

ENTRYPOINT ["dotnet", "Oms.UI.Web.dll"]

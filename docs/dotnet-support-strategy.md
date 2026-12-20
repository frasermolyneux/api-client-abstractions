# .NET Support Strategy

## Target Frameworks

This library targets **.NET 10** and **.NET 11**. All projects multi-target `net10.0` and `net11.0`:

```xml
<TargetFrameworks>net10.0;net11.0</TargetFrameworks>
```

This allows a single NuGet package to serve both runtimes without separate distributions.
.NET 9 consumers must upgrade their runtime or remain on a prior compatible package version.

## Dependency Management

### Universal Dependencies

Most dependencies work across both frameworks without conditional logic:

```xml
<ItemGroup>
  <PackageReference Include="Azure.Identity" Version="1.17.1" />
  <PackageReference Include="Newtonsoft.Json" Version="13.0.4" />
  <PackageReference Include="RestSharp" Version="113.1.0" />
</ItemGroup>
```

Use stable releases compatible with both `net10.0` and `net11.0`.

### Conditional References

Only use conditional references when a package requires it (e.g., ASP.NET Core test packages that version-match the framework):

```xml
<ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
  <PackageReference Include="Microsoft.AspNetCore.Mvc.Testing" Version="10.0.16" />
</ItemGroup>

<ItemGroup Condition="'$(TargetFramework)' == 'net11.0'">
  <PackageReference Include="Microsoft.AspNetCore.Mvc.Testing" Version="11.0.1" />
</ItemGroup>
```

For ASP.NET Core types in class libraries, use framework references instead of packages:

```xml
<ItemGroup>
  <FrameworkReference Include="Microsoft.AspNetCore.App" />
</ItemGroup>
```

## Automated Dependency Updates

Dependabot is configured to handle minor and patch updates automatically:

```yaml
updates:
  - package-ecosystem: "nuget"
    directory: "/src"
    schedule:
      interval: "daily"
    ignore:
      - dependency-name: "*"
        update-types: ["version-update:semver-major"]
```

- ✅ Patch updates (e.g., 1.17.1 → 1.17.2) are automatic
- ✅ Minor updates (e.g., 1.17.x → 1.18.0) are automatic  
- ❌ Major updates (e.g., 1.x → 2.0) require manual review

## CI/CD

GitHub Actions workflows install both SDK versions and run builds/tests for both frameworks:

```yaml
- uses: frasermolyneux/actions/dotnet-ci@a6271c58ed8e8f3b6fbdb738ac7566863fdc38c8 # dotnet-ci/v2.1.2
  with:
    test-reporting: "true"
    dotnet-version: |
      10.0.x
      11.0.x
    src-folder: "src"
```

Unit and integration invocations retain separate TRX artifacts with every target-framework
execution. The PR workflow publishes their bounded counts and artifact links through the shared
test-results summary action; build/test failures remain authoritative. See the
[shared reporting contract](https://github.com/frasermolyneux/actions/blob/main/docs/dotnet-test-reporting.md).

For detailed dependency maintenance procedures, see [package-maintenance.md](package-maintenance.md).

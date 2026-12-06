# Migration.FromMediatR

A small e-commerce program written the MediatR way (requests, handlers, a notification with two handlers, two pipeline behaviors) and running on Sinew through `Sinew.Compat.MediatR`. It is the sample for the migration page, `docs/introduction/from-mediatr.md`.

```powershell
dotnet run -c Release --project samples/Migration.FromMediatR
```

## What changed versus real MediatR

`Shop.cs` holds every request, handler, notification and behavior. It is **unchanged**: the same file compiles against `MediatR` 12.5.0 and against `Sinew.Compat.MediatR`. It was built both ways, with the same output. Nothing in it was written for Sinew.

Eight lines of `Program.cs` and one line of the project file differ.

**Project file** (1 line)

```diff
-<PackageReference Include="MediatR" Version="12.5.0" />
+<PackageReference Include="Sinew.Compat.MediatR" Version="..." />
```

Inside this repository the package is a project reference, so the sample also references the generator as an analyzer and imports the package's `buildTransitive` props by hand (the lines under the comment in the project file). A NuGet reference carries both on its own. A scratch project that referenced only the packed `Sinew.Compat.MediatR` package, with this `Shop.cs` and `Program.cs`, built and printed the same output.

**Program.cs** (8 lines)

```diff
+using Sinew;
-services.AddMediatR(cfg =>
+services.AddSinew(o => o.UseMediatRCompatibility(cfg =>
 {
-    cfg.RegisterServicesFromAssemblyContaining<Program>();
     cfg.AddOpenBehavior(typeof(LoggingBehavior<,>));
     cfg.AddOpenBehavior(typeof(ValidationBehavior<,>));
-});
+}));
+services.AddFromMediatRModule();
+await using var scope = provider.CreateAsyncScope();
+scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("migration-sample"));
-var mediator = provider.GetRequiredService<IMediator>();
+var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
```

- The registration moves into `AddSinew`. The behaviors keep their order, and the assembly scan is gone because the source generator finds the handlers at build time.
- `AddFromMediatRModule()` registers what the generator found in this project. Its name comes from the assembly name, `Migration.FromMediatR`. Every project that contains handlers has one.
- Sinew resolves `IMediator` from a scope and denies a dispatch when the scope has no caller. A web host sets the caller from the authenticated user once per request. This console program is its own entry point, so it runs as the system. Without those two lines the first `Send` throws `DispatchFailedException` (`no-caller-context`).

## What this sample does not show

The migration page promises more than stage 1 delivers: `Send(object)`, streaming, pre- and post-processors, exception handlers, custom notification publishers and open-generic handlers do not compile under this package. The full list, and the behavioural differences, are in `src/Sinew.Compat.MediatR/README.md`.

The project sets `NoWarn` for CA2016: this repository builds with the recommended analyzers as errors, and they ask the behaviors to write `next(cancellationToken)` instead of `next()`. Both work; the token is passed on either way.

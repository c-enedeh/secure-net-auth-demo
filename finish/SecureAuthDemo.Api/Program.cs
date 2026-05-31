using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using SecureAuthDemo.Api.Auth;
using SecureAuthDemo.Api.Configuration;
using SecureAuthDemo.Api.Data;
using SecureAuthDemo.Api.Domain;
using SecureAuthDemo.Api.Dtos;
using System.Text;

var builder = WebApplication.CreateBuilder(args);

// Config: DbContext (SQLite)
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Data Source=secureauthdemo.db";

builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseSqlite(connectionString));

builder.Services.AddIdentity<IdentityUser, IdentityRole>(options =>
{
    options.Password.RequireDigit = true;
    options.Password.RequiredLength = 8;
    options.Password.RequireNonAlphanumeric = false;
    options.Password.RequireUppercase = true;
    options.Password.RequireLowercase = true;
    options.User.RequireUniqueEmail = true;

    options.Lockout.AllowedForNewUsers = true;
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
})
.AddEntityFrameworkStores<ApplicationDbContext>()
.AddDefaultTokenProviders();

// JWT Auth — all validation parameters enabled
var jwtSection = builder.Configuration.GetSection("Jwt");
var key = jwtSection["Key"] ?? string.Empty;

if (string.IsNullOrWhiteSpace(key))
    throw new InvalidOperationException(
        "Jwt:Key is not configured. Use dotnet user-secrets or an environment variable.");

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
        ValidateIssuer   = true,
        ValidIssuer      = jwtSection["Issuer"],
        ValidateAudience = true,
        ValidAudience    = jwtSection["Audience"],
        ValidateLifetime = true,
        ClockSkew        = TimeSpan.Zero
    };
});

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("AdminOnly", policy => policy.RequireRole("Admin"));
    options.AddPolicy("AdminMfa",  policy =>
        policy.RequireRole("Admin")
              .RequireClaim("amr", "mfa"));
});

builder.Services.AddSingleton<ITokenService, TokenService>();

var app = builder.Build();

// Ensure database created and migrations applied
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    db.Database.Migrate();
    try
    {
        IdentitySeeder.SeedAdminAsync(scope.ServiceProvider).GetAwaiter().GetResult();
    }
    catch
    {
        // Intentionally swallow for demo; avoid leaking details
    }
}

app.UseHttpsRedirection();

app.MapGet("/", () => Results.Ok(new { message = "SecureAuthDemo.Api running" }));

// Auth endpoints
app.MapPost("/api/auth/register", async (
    RegisterRequest req,
    UserManager<IdentityUser> userManager,
    ApplicationDbContext db) =>
{
    var user = new IdentityUser { UserName = req.Email, Email = req.Email };
    var result = await userManager.CreateAsync(user, req.Password);

    if (!result.Succeeded)
    {
        var errors = result.Errors.Select(e => e.Description).ToArray();
        return Results.ValidationProblem(errors.ToDictionary(e => e, e => new[] { e }));
    }

    await SampleDataSeeder.SeedOrdersForUserAsync(db, user.Id);

    return Results.Created($"/api/users/{user.Id}", new { user.Id, user.Email });
});

app.MapPost("/api/auth/login", async (
    LoginRequest req,
    UserManager<IdentityUser> userManager,
    ITokenService tokenService) =>
{
    var user = await userManager.FindByEmailAsync(req.Email);
    if (user is null)
        return Results.BadRequest(new { error = "Invalid credentials" });

    var passwordValid = await userManager.CheckPasswordAsync(user, req.Password);
    if (!passwordValid)
        return Results.BadRequest(new { error = "Invalid credentials" });

    var roles = await userManager.GetRolesAsync(user);
    var token = tokenService.CreateToken(user, roles);

    return Results.Ok(new
    {
        access_token = token,
        user = new { user.Id, user.Email, roles }
    });
});

// Orders endpoints
app.MapGet("/api/orders", async (
    ClaimsPrincipal principal,
    ApplicationDbContext db) =>
{
    var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
    if (string.IsNullOrEmpty(userId)) return Results.Unauthorized();

    var orders = await db.Orders
        .Where(o => o.OwnerUserId == userId)
        .OrderByDescending(o => o.CreatedAt)
        .Select(o => new { o.Id, o.OrderNumber, o.Total, o.CreatedAt })
        .ToListAsync();

    return Results.Ok(orders);
}).RequireAuthorization();

app.MapGet("/api/orders/{id:int}", async (
    int id,
    ClaimsPrincipal principal,
    ApplicationDbContext db) =>
{
    var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
    if (string.IsNullOrEmpty(userId)) return Results.Unauthorized();

    var order = await db.Orders
        .Where(o => o.Id == id && o.OwnerUserId == userId)
        .Select(o => new { o.Id, o.OrderNumber, o.Total, o.CreatedAt })
        .FirstOrDefaultAsync();

    return order is null ? Results.NotFound() : Results.Ok(order);
}).RequireAuthorization();

// Admin endpoints
app.MapGet("/api/admin/orders", async (ApplicationDbContext db) =>
{
    var orders = await db.Orders
        .OrderByDescending(o => o.CreatedAt)
        .ToListAsync();
    return Results.Ok(orders);
}).RequireAuthorization("AdminOnly");

app.MapDelete("/api/admin/orders/{id:int}", async (
    int id,
    ApplicationDbContext db) =>
{
    var order = await db.Orders.FindAsync(id);
    if (order is null) return Results.NotFound();
    db.Orders.Remove(order);
    await db.SaveChangesAsync();
    return Results.NoContent();
}).RequireAuthorization("AdminMfa");

app.Run();

using System.Net.Http.Headers;
using System.Text.Json;
using GameServer.API.Client;
using GameServer.Web.Configurations;
using GameServer.Web.Models;

namespace GameServer.Web.Services.Auth;

public class AuthApiService(
    IHttpClientFactory httpClientFactory,
    GameServerDockerApi apiOptions,
    JwtAuthenticationStateProvider authStateProvider,
    ILogger<AuthApiService> logger,
    IAuthApi? authApi = null,
    IUsersApi? usersApi = null,
    IGroupsApi? groupsApi = null) : IAuthApiService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private async Task<HttpClient> CreateClientAsync()
    {
        var client = httpClientFactory.CreateClient();
        var baseUri = apiOptions.BaseUri ?? "http://localhost:5164/";
        if (!baseUri.EndsWith('/'))
        {
            baseUri += "/";
        }
        client.BaseAddress = new Uri(baseUri);

        var token = await authStateProvider.GetTokenAsync().ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(token))
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private async Task<IAuthApi> ResolveAuthApiAsync()
        => authApi ?? new AuthApi(await CreateClientAsync().ConfigureAwait(false));

    private async Task<IUsersApi> ResolveUsersApiAsync()
        => usersApi ?? new UsersApi(await CreateClientAsync().ConfigureAwait(false));

    private async Task<IGroupsApi> ResolveGroupsApiAsync()
        => groupsApi ?? new GroupsApi(await CreateClientAsync().ConfigureAwait(false));

    public async Task<(bool Success, string? Error, LoginResponse? Response)> LoginAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        try
        {
            var api = await ResolveAuthApiAsync().ConfigureAwait(false);
            var dto = await api.LoginAsync(new LoginRequestDto { Username = username, Password = password }, cancellationToken).ConfigureAwait(false);
            if (dto is not null)
            {
                var loginResponse = new LoginResponse(
                    dto.Token ?? string.Empty,
                    dto.UserId,
                    dto.Username ?? string.Empty,
                    dto.Email,
                    dto.Role ?? string.Empty,
                    dto.Groups?.ToList() ?? [],
                    dto.ExpiresAtUtc.UtcDateTime);

                await authStateProvider.MarkUserAsAuthenticatedAsync(loginResponse.Token).ConfigureAwait(false);
                return (true, null, loginResponse);
            }

            return (false, "Invalid username or password.", null);
        }
        catch (AuthApiException<ProblemDetails> ex)
        {
            return (false, ExtractProblemDetailsError(ex.Result, ex.Response, "Invalid username or password."), null);
        }
        catch (AuthApiException ex)
        {
            return (false, ExtractApiError(ex.Response, "Invalid username or password."), null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error during login for user {Username}", username);
            return (false, "Could not connect to authentication service.", null);
        }
    }

    public async Task<(bool Success, string? Error, string? Message)> RegisterAsync(string username, string? email, string password, CancellationToken cancellationToken = default)
    {
        try
        {
            var api = await ResolveAuthApiAsync().ConfigureAwait(false);
            return await api.RegisterWithMessageAsync(new RegisterRequestDto
            {
                Username = username,
                Email = email,
                Password = password
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error during registration for user {Username}", username);
            return (false, "Could not connect to authentication service.", null);
        }
    }

    public async Task<UserProfile?> GetCurrentUserAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var api = await ResolveAuthApiAsync().ConfigureAwait(false);
            var dto = await api.GetCurrentUserAsync(cancellationToken).ConfigureAwait(false);
            return dto is null
                ? null
                : new UserProfile(
                    dto.Id,
                    dto.Username ?? string.Empty,
                    dto.Email,
                    dto.Role ?? string.Empty,
                    dto.Groups?.ToList() ?? [],
                    dto.CreatedAt.UtcDateTime,
                    dto.LastLoginAt?.UtcDateTime);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not fetch current user profile");
            return null;
        }
    }

    public async Task<(bool Success, string? Error)> ChangePasswordAsync(string currentPassword, string newPassword, CancellationToken cancellationToken = default)
    {
        try
        {
            var api = await ResolveAuthApiAsync().ConfigureAwait(false);
            await api.ChangePasswordAsync(new ChangePasswordRequestDto
            {
                CurrentPassword = currentPassword,
                NewPassword = newPassword
            }, cancellationToken).ConfigureAwait(false);

            return (true, null);
        }
        catch (AuthApiException ex)
        {
            return (false, ExtractApiError(ex.Response, "Could not change password."));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error changing password");
            return (false, ex.Message);
        }
    }

    public async Task<IReadOnlyList<UserModel>> GetUsersAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var api = await ResolveUsersApiAsync().ConfigureAwait(false);
            var items = await api.GetAllAsync(cancellationToken).ConfigureAwait(false);
            return items?.Select(u => new UserModel(
                u.Id,
                u.Username ?? string.Empty,
                u.Email,
                u.Role ?? string.Empty,
                u.IsActive,
                u.Groups?.ToList() ?? [],
                u.CreatedAt.UtcDateTime,
                u.LastLoginAt?.UtcDateTime)).ToList() ?? [];
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error getting users list");
            return Array.Empty<UserModel>();
        }
    }

    public async Task<UserDetailModel?> GetUserByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        try
        {
            var api = await ResolveUsersApiAsync().ConfigureAwait(false);
            var dto = await api.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
            return dto is null ? null : MapUserDetail(dto);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error getting user {Id}", id);
            return null;
        }
    }

    public async Task<(bool Success, string? Error, UserDetailModel? User)> CreateUserAsync(CreateUserRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            var api = await ResolveUsersApiAsync().ConfigureAwait(false);
            var dto = await api.CreateAsync(new CreateUserRequestDto
            {
                Username = request.Username,
                Email = request.Email,
                Password = request.Password,
                Role = request.Role,
                GroupIds = request.GroupIds?.ToList(),
                IsActive = request.IsActive
            }, cancellationToken).ConfigureAwait(false);

            return (true, null, dto is null ? null : MapUserDetail(dto));
        }
        catch (UsersApiException ex)
        {
            return (false, ExtractApiError(ex.Response, "Failed to create user."), null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating user {Username}", request.Username);
            return (false, ex.Message, null);
        }
    }

    public async Task<(bool Success, string? Error, UserDetailModel? User)> UpdateUserAsync(int id, UpdateUserRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            var api = await ResolveUsersApiAsync().ConfigureAwait(false);
            var dto = await api.UpdateAsync(id, new UpdateUserRequestDto
            {
                Email = request.Email,
                Role = request.Role,
                IsActive = request.IsActive,
                NewPassword = request.NewPassword,
                GroupIds = request.GroupIds?.ToList()
            }, cancellationToken).ConfigureAwait(false);

            return (true, null, dto is null ? null : MapUserDetail(dto));
        }
        catch (UsersApiException ex)
        {
            return (false, ExtractApiError(ex.Response, "Failed to update user."), null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error updating user {Id}", id);
            return (false, ex.Message, null);
        }
    }

    public async Task<(bool Success, string? Error)> DeleteUserAsync(int id, CancellationToken cancellationToken = default)
    {
        try
        {
            var api = await ResolveUsersApiAsync().ConfigureAwait(false);
            await api.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
            return (true, null);
        }
        catch (UsersApiException ex)
        {
            return (false, ExtractApiError(ex.Response, "Failed to delete user."));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error deleting user {Id}", id);
            return (false, ex.Message);
        }
    }

    public async Task<IReadOnlyList<GroupModel>> GetGroupsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var api = await ResolveGroupsApiAsync().ConfigureAwait(false);
            var items = await api.GetAllAsync(cancellationToken).ConfigureAwait(false);
            return items?.Select(g => new GroupModel(
                g.Id,
                g.Name ?? string.Empty,
                g.Description,
                g.MemberCount,
                g.ServerCount,
                g.CreatedAt.UtcDateTime)).ToList() ?? [];
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error getting groups list");
            return Array.Empty<GroupModel>();
        }
    }

    public async Task<GroupDetailModel?> GetGroupByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        try
        {
            var api = await ResolveGroupsApiAsync().ConfigureAwait(false);
            var dto = await api.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
            return dto is null ? null : MapGroupDetail(dto);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error getting group {Id}", id);
            return null;
        }
    }

    public async Task<(bool Success, string? Error, GroupDetailModel? Group)> CreateGroupAsync(CreateGroupRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            var api = await ResolveGroupsApiAsync().ConfigureAwait(false);
            var dto = await api.CreateAsync(new CreateGroupRequestDto
            {
                Name = request.Name,
                Description = request.Description
            }, cancellationToken).ConfigureAwait(false);

            return (true, null, dto is null ? null : MapGroupDetail(dto));
        }
        catch (GroupsApiException ex)
        {
            return (false, ExtractApiError(ex.Response, "Failed to create group."), null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating group {Name}", request.Name);
            return (false, ex.Message, null);
        }
    }

    public async Task<(bool Success, string? Error, GroupDetailModel? Group)> UpdateGroupAsync(int id, UpdateGroupRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            var api = await ResolveGroupsApiAsync().ConfigureAwait(false);
            var dto = await api.UpdateAsync(id, new UpdateGroupRequestDto
            {
                Name = request.Name,
                Description = request.Description
            }, cancellationToken).ConfigureAwait(false);

            return (true, null, dto is null ? null : MapGroupDetail(dto));
        }
        catch (GroupsApiException ex)
        {
            return (false, ExtractApiError(ex.Response, "Failed to update group."), null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error updating group {Id}", id);
            return (false, ex.Message, null);
        }
    }

    public async Task<(bool Success, string? Error)> DeleteGroupAsync(int id, CancellationToken cancellationToken = default)
    {
        try
        {
            var api = await ResolveGroupsApiAsync().ConfigureAwait(false);
            await api.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
            return (true, null);
        }
        catch (GroupsApiException ex)
        {
            return (false, ExtractApiError(ex.Response, "Failed to delete group."));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error deleting group {Id}", id);
            return (false, ex.Message);
        }
    }

    public async Task<(bool Success, string? Error, GroupDetailModel? Group)> SetGroupMembersAsync(int id, IReadOnlyList<int> userIds, CancellationToken cancellationToken = default)
    {
        try
        {
            var api = await ResolveGroupsApiAsync().ConfigureAwait(false);
            var dto = await api.SetMembersAsync(id, new SetGroupMembersRequestDto
            {
                UserIds = userIds.ToList()
            }, cancellationToken).ConfigureAwait(false);

            return (true, null, dto is null ? null : MapGroupDetail(dto));
        }
        catch (GroupsApiException ex)
        {
            return (false, ExtractApiError(ex.Response, "Failed to set group members."), null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error setting group members for group {Id}", id);
            return (false, ex.Message, null);
        }
    }

    public async Task<(bool Success, string? Error, GroupDetailModel? Group)> SetGroupServersAsync(int id, IReadOnlyList<ServerGroupAssignmentModel> servers, CancellationToken cancellationToken = default)
    {
        try
        {
            var api = await ResolveGroupsApiAsync().ConfigureAwait(false);
            var dto = await api.SetServersAsync(id, new SetGroupServersRequestDto
            {
                Servers = servers.Select(s => new ServerGroupAssignmentDto
                {
                    ServerId = s.ServerId,
                    AccessLevel = s.AccessLevel
                }).ToList()
            }, cancellationToken).ConfigureAwait(false);

            return (true, null, dto is null ? null : MapGroupDetail(dto));
        }
        catch (GroupsApiException ex)
        {
            return (false, ExtractApiError(ex.Response, "Failed to set group server access."), null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error setting group server access for group {Id}", id);
            return (false, ex.Message, null);
        }
    }

    private static UserDetailModel MapUserDetail(UserDetailDto dto)
    {
        return new UserDetailModel(
            dto.Id,
            dto.Username ?? string.Empty,
            dto.Email,
            dto.Role ?? string.Empty,
            dto.IsActive,
            dto.Groups?.Select(g => new UserGroupMembershipModel(g.GroupId, g.GroupName ?? string.Empty)).ToList() ?? [],
            dto.CreatedAt.UtcDateTime,
            dto.UpdatedAt.UtcDateTime,
            dto.LastLoginAt?.UtcDateTime);
    }

    private static GroupDetailModel MapGroupDetail(GroupDetailDto dto)
    {
        return new GroupDetailModel(
            dto.Id,
            dto.Name ?? string.Empty,
            dto.Description,
            dto.Members?.Select(m => new GroupMemberModel(m.UserId, m.Username ?? string.Empty, m.Email, m.Role ?? string.Empty)).ToList() ?? [],
            dto.Servers?.Select(s => new GroupServerAccessModel(s.GameServerId, s.ServerId ?? string.Empty, s.ServerName ?? string.Empty, s.AccessLevel ?? string.Empty)).ToList() ?? [],
            dto.CreatedAt.UtcDateTime,
            dto.UpdatedAt.UtcDateTime);
    }

    private static string ExtractProblemDetailsError(ProblemDetails? problem, string? responseBody, string fallback)
    {
        if (problem?.AdditionalProperties is not null &&
            problem.AdditionalProperties.TryGetValue("error", out var errorVal) &&
            errorVal is not null &&
            !string.IsNullOrWhiteSpace(errorVal.ToString()))
        {
            return errorVal.ToString()!;
        }

        if (!string.IsNullOrWhiteSpace(problem?.Detail))
        {
            return problem.Detail;
        }

        if (!string.IsNullOrWhiteSpace(problem?.Title))
        {
            return problem.Title;
        }

        return ExtractApiError(responseBody, fallback);
    }

    private static string ExtractApiError(string? responseBody, string fallback)
        => ExtractJsonField(responseBody, "error") ?? fallback;

    private static string? ExtractJsonField(string? responseBody, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(fieldName, out var prop) &&
                prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }
        }
        catch
        {
            // Non-JSON response body
        }

        return null;
    }
}

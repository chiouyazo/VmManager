using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class UserServiceAuthorizationTests : IDisposable
{
    private readonly TestPaths _paths = new TestPaths();
    private readonly UserService _users;
    private readonly UserAccount _admin;
    private readonly UserAccount _manager;

    public UserServiceAuthorizationTests()
    {
        _users = new UserService(_paths, NullLogger<UserService>.Instance);
        _admin = _users.GetByUsername("admin")!;
        _users.CreateUser(
            "manager@example.com",
            "Manager-pw-1!",
            [Permission.UsersManage, Permission.VmCreate],
            false
        );
        _manager = _users.GetByUsername("manager@example.com")!;
    }

    public void Dispose() => _paths.Dispose();

    [Fact]
    public void Non_admin_cannot_create_an_admin()
    {
        Action act = () => _users.CreateUser("evil", "Pw-123456!", [], true, _manager);

        act.Should().Throw<UserAuthorizationException>();
        _users.GetByUsername("evil").Should().BeNull();
    }

    [Fact]
    public void Admin_can_create_an_admin()
    {
        _users.CreateUser("second", "Pw-123456!", [], true, _admin);

        _users.GetByUsername("second")!.IsAdmin.Should().BeTrue();
    }

    [Fact]
    public void Non_admin_cannot_grant_permissions_it_does_not_hold()
    {
        Action act = () =>
            _users.CreateUser(
                "a@example.com",
                "Pw-123456!",
                [Permission.VmDelete],
                false,
                _manager
            );

        act.Should().Throw<UserAuthorizationException>();
    }

    [Fact]
    public void Non_admin_can_grant_permissions_it_holds()
    {
        _users.CreateUser("a@example.com", "Pw-123456!", [Permission.VmCreate], false, _manager);

        _users.GetByUsername("a@example.com")!.Permissions.Should().Contain(Permission.VmCreate);
    }

    [Fact]
    public void Updating_permissions_only_requires_holding_the_added_ones()
    {
        _users.CreateUser("b@example.com", "Pw-123456!", [Permission.VmDelete], false, _admin);

        Action keep = () =>
            _users.UpdatePermissions(
                "b@example.com",
                [Permission.VmDelete, Permission.VmCreate],
                _manager
            );
        Action add = () =>
            _users.UpdatePermissions(
                "b@example.com",
                [Permission.VmDelete, Permission.SettingsView],
                _manager
            );

        keep.Should().NotThrow();
        add.Should().Throw<UserAuthorizationException>();
    }

    [Fact]
    public void Non_admin_cannot_change_the_admin_flag()
    {
        _users.CreateUser("c@example.com", "Pw-123456!", [], false, _admin);

        Action grant = () => _users.UpdateAdmin("c@example.com", true, _manager);
        Action unchanged = () => _users.UpdateAdmin("c@example.com", false, _manager);

        grant.Should().Throw<UserAuthorizationException>();
        unchanged.Should().NotThrow();
        _users.GetByUsername("c@example.com")!.IsAdmin.Should().BeFalse();
    }

    [Fact]
    public void Non_admin_cannot_touch_admin_accounts()
    {
        Action[] attempts =
        [
            () => _users.UpdateEmail("admin", "x@example.com", _manager),
            () => _users.ChangePassword("admin", "New-pw-123456!", _manager),
            () => _users.DeleteUser("admin", _manager),
            () => _users.SetMustChangePassword("admin", true, _manager),
            () => _users.RenameUser("admin", "root", _manager),
            () => _users.UpdatePermissions("admin", [], _manager),
            () => _users.UpdateAdmin("admin", false, _manager),
        ];

        foreach (Action attempt in attempts)
            attempt.Should().Throw<UserAuthorizationException>();
        _users.GetByUsername("admin").Should().NotBeNull();
    }

    [Fact]
    public void Admin_can_manage_other_admins()
    {
        _users.CreateUser("second", "Pw-123456!", [], true, _admin);

        Action act = () => _users.ChangePassword("second", "New-pw-123456!", _admin);

        act.Should().NotThrow();
    }

    [Fact]
    public void Actor_without_users_manage_is_rejected()
    {
        _users.CreateUser("plain@example.com", "Pw-123456!", [Permission.VmCreate], false);
        UserAccount plain = _users.GetByUsername("plain@example.com")!;

        Action act = () => _users.UpdateEmail("manager@example.com", "m2@example.com", plain);

        act.Should().Throw<UserAuthorizationException>();
    }

    [Fact]
    public void Scoped_principal_does_not_inherit_the_admin_rights_of_its_account()
    {
        UserAccount scoped = new UserAccount
        {
            Id = _admin.Id,
            Username = "admin",
            IsAdmin = false,
            Permissions = [Permission.UsersManage],
        };

        Action act = () => _users.CreateUser("evil", "Pw-123456!", [], true, scoped);

        act.Should().Throw<UserAuthorizationException>();
    }

    [Fact]
    public void Deleted_actor_is_rejected()
    {
        UserAccount ghost = new UserAccount
        {
            Id = "gone",
            Username = "ghost",
            IsAdmin = true,
        };

        Action act = () => _users.UpdateEmail("manager@example.com", "m2@example.com", ghost);

        act.Should().Throw<UserAuthorizationException>();
    }

    [Fact]
    public void Own_password_cannot_be_reset_through_the_admin_path()
    {
        Action act = () => _users.ChangePassword("manager@example.com", "New-pw-123456!", _manager);

        act.Should().Throw<UserAuthorizationException>();
    }

    [Fact]
    public void Own_password_change_requires_the_current_password()
    {
        string stampBefore = _users.GetByUsername("manager@example.com")!.PasswordStamp;

        bool wrong = _users.TryChangeOwnPassword("manager@example.com", "nope", "New-pw-123456!");
        bool empty = _users.TryChangeOwnPassword("manager@example.com", "", "New-pw-123456!");
        bool right = _users.TryChangeOwnPassword(
            "manager@example.com",
            "Manager-pw-1!",
            "New-pw-123456!"
        );

        wrong.Should().BeFalse();
        empty.Should().BeFalse();
        right.Should().BeTrue();
        _users.ValidateCredentials("manager@example.com", "New-pw-123456!").Should().BeTrue();
        _users.ValidateCredentials("manager@example.com", "Manager-pw-1!").Should().BeFalse();
        _users.GetByUsername("manager@example.com")!.PasswordStamp.Should().NotBe(stampBefore);
    }

    [Fact]
    public void Failed_login_of_unknown_user_does_not_log_the_submitted_name()
    {
        CapturingLogger<UserService> logger = new CapturingLogger<UserService>();
        using TestPaths paths = new TestPaths();
        UserService users = new UserService(paths, logger);

        bool valid = users.ValidateCredentials("typed-secret-password", "x");

        valid.Should().BeFalse();
        logger.Messages.Should().NotContain(m => m.Contains("typed-secret-password"));
    }

    [Fact]
    public void Generated_credentials_file_is_removed_after_the_admin_changed_the_password()
    {
        string file = Path.Combine(_paths.AppDataDir, "api-credentials.txt");
        File.Exists(file).Should().BeTrue();
        string content = File.ReadAllText(file);

        _users.ChangePassword("admin", "Changed-pw-123!");

        File.Exists(file).Should().BeFalse();
        File.WriteAllText(file, content);
        UserService restarted = new UserService(_paths, NullLogger<UserService>.Instance);
        File.Exists(file).Should().BeFalse();
        restarted.ValidateCredentials("admin", "Changed-pw-123!").Should().BeTrue();
    }

    [Fact]
    public void Credentials_file_is_kept_while_the_generated_password_is_still_valid()
    {
        string file = Path.Combine(_paths.AppDataDir, "api-credentials.txt");

        _ = new UserService(_paths, NullLogger<UserService>.Instance);

        File.Exists(file).Should().BeTrue();
    }

    [Fact]
    public void Orphan_vms_belong_to_the_real_admin()
    {
        VmOwnershipService ownership = new VmOwnershipService(
            _paths,
            NullLogger<VmOwnershipService>.Instance,
            _users
        );
        ownership.GetOwner("orphan").Should().Be("admin");

        _users.RenameUser("admin", "boss");

        ownership.GetOwner("orphan").Should().Be("boss");
    }
}

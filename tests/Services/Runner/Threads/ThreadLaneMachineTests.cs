using FluentAssertions;
using PKS.Commands.Agentics.Runner;
using PKS.Infrastructure.Services.Runner.Threads;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner.Threads;

public class ThreadLaneMachineTests
{
    private const string Mounts = """
        1 0 0:1 / / rw - overlay overlay rw
        2 1 0:2 / /tmp rw,nosuid - tmpfs tmpfs rw
        3 1 9:2 /ws /workspaces rw shared:1 - ext4 /dev/md2 rw
        4 3 0:3 / /workspaces/ram\040disk rw - tmpfs tmpfs rw
        5 3 9:3 / /workspaces/covered rw - ext4 /dev/md3 rw
        6 5 0:4 / /workspaces/covered rw - tmpfs tmpfs rw
        """;

    [Theory]
    [InlineData("/workspaces/threads", true)]
    [InlineData("/workspaces/ram disk/threads", false)]
    [InlineData("/workspaces/ram", true)]
    [InlineData("/workspaces/covered/threads", false)]
    [InlineData("/tmp/threads", false)]
    [InlineData("/tmpfoo", false)]
    [InlineData("/home/node/threads", false)]
    public void The_state_folder_must_be_on_a_real_mount(string path, bool allowed) =>
        (ThreadLaneMachine.RefuseStateFolder(path, Mounts) is null).Should().Be(allowed);

    [Fact]
    public void A_link_is_judged_by_where_it_leads()
    {
        if (!OperatingSystem.IsLinux()) return;
        var link = Path.Combine(AppContext.BaseDirectory, $"link-{Guid.NewGuid():N}");
        File.CreateSymbolicLink(link, "/dev/shm");
        try
        {
            ThreadLaneMachine.ResolveLinks(Path.Combine(link, "not", "there")).Should().Be("/dev/shm/not/there");
            ThreadLaneMachine.RefuseStateFolder(Path.Combine(link, "threads")).Should().Contain("in memory");
        }
        finally { File.Delete(link); }
    }

    [Theory]
    [InlineData("12 (a) b (c) S 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 4711 20", 4711L)]
    [InlineData("12 (sh) Z 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 4711 20", null)]
    public void A_process_is_recognised_by_its_start_time(string stat, long? expected) =>
        ThreadLaneMachine.ParseStartTime(stat).Should().Be(expected);

    [Theory]
    [InlineData("0::/system.slice/pks-threads.service\n", "systemd\n", "pks-threads.service")]
    [InlineData("0::/user.slice/user-1000.slice/session-3.scope\n", "systemd\n", null)]
    [InlineData("0::/init\n", "docker-init\n", null)]
    [InlineData("", "", null)]
    public void A_systemd_service_is_noticed(string cgroup, string init, string? unit) =>
        ThreadLaneMachine.SystemdService(cgroup, init).Should().Be(unit);

    [Theory]
    [InlineData("no login in ~/.agent/auth.json", "no login in [path]")]
    [InlineData("missing /home/poul/x y", "missing [path] y")]
    [InlineData("run /login", "run /login")]
    public void Paths_are_hidden(string text, string expected) => ThreadLaneNames.HidePaths(text).Should().Be(expected);

    [Fact]
    public void The_option_stands_alone_and_needs_a_state_folder_and_a_policy()
    {
        static AgenticsRunnerRunCommand.Settings Complete() => new() { Threads = true, State = "/s", Policy = "/p" };

        ThreadLaneMode.Refuse(Complete()).Should().BeNull();
        ThreadLaneMode.Refuse(new() { Threads = true, State = "/s" }).Should().NotBeNull();
        ThreadLaneMode.Refuse(new() { Threads = true, Policy = "/p" }).Should().NotBeNull();

        var withProject = Complete();
        withProject.Project = "poul/one";
        ThreadLaneMode.Refuse(withProject).Should().NotBeNull();
    }
}

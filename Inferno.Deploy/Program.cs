// Deploys Inferno to the Pi over SSH.
//
// HOST PREREQUISITE: the deploy user (pi) must have passwordless sudo, because
// the provisioning steps run `sudo` over a non-interactive SSH session (no TTY to
// type a password into). On a fresh Pi, set it up once:
//
//   echo 'pi ALL=(ALL) NOPASSWD:ALL' | sudo tee /etc/sudoers.d/010_pi-nopasswd
//   sudo chmod 440 /etc/sudoers.d/010_pi-nopasswd
//
// Without it, the first remote step fails with "sudo: a password is required".
// The services themselves don't run as pi: they run as the unprivileged
// `inferno` user this program creates (INF-28).
//
// The deploy also enables the I2C + SPI interfaces and pins the relay GPIOs off in
// config.txt, so a fresh Pi needs ONE reboot after the first deploy for the /dev
// nodes and the boot-time pin state to take effect.
//
// Layout on the Pi:
//   /opt/dotnet                      .NET runtime (hash-checked download)
//   /opt/inferno/releases/<svc>-<h>  one directory per published build
//   /opt/inferno/<svc>               symlink to the live release
//   /etc/inferno/mqtt.env            MQTT settings, root-only (0600)
using System.Security.Cryptography;
using System.Text;
using Pulumi;
using Pulumi.Command.Remote;
using Pulumi.Command.Remote.Inputs;
using Pulumi.Command.Local;
using LocalCommand = Pulumi.Command.Local.Command;
using RemoteCommand = Pulumi.Command.Remote.Command;

return await Deployment.RunAsync(() =>
{
    var config = new Config();
    var piHost = config.Get("piHost") ?? "inferno";
    var piUser = config.Get("piUser") ?? "pi";
    var privateKeyPath = config.Get("privateKeyPath") ?? "~/.ssh/id_rsa";
    var mqttBrokerAddress = config.Get("mqttBrokerAddress") ?? "localhost";
    var mqttUsername = config.Get("mqttUsername") ?? "";
    // Secret: never in plain text in state, logs, or a world-readable unit (INF-15).
    var mqttPassword = config.GetSecret("mqttPassword") ?? Output.CreateSecret("");
    // .NET runtime identifier of the Pi's OS: linux-arm64 for 64-bit Raspberry Pi
    // OS, linux-arm for 32-bit.
    var piRuntime = config.Get("piRuntime") ?? "linux-arm64";
    // How long a deploy waits for a cook (or its cool-down) to end before giving
    // up. It never restarts the API under a fire (INF-5).
    var guardMaxWaitMinutes = config.GetInt32("deployGuardMaxWaitMinutes") ?? 60;
    // Bump this (env set deployToken <anything-new>) to force a full
    // reprovision when the host is rebuilt under the same name.
    var deployToken = config.Get("deployToken") ?? "";

    const string appRoot = "/opt/inferno";
    const string dotnetRoot = "/opt/dotnet";
    const string serviceUser = "inferno";
    const string dotnetChannel = "10.0";

    // Identity of the deploy target. Pulumi's command resources can't observe
    // remote drift -- they only know whether the command ran once. So we make
    // every remote operation depend on this value: change the host/user (a new
    // Pi) or bump deployToken (a rebuilt Pi) and all provisioning re-runs,
    // converging the target instead of silently no-op'ing.
    var targetId = $"{piUser}@{piHost}|{deployToken}";

    var expandedKeyPath = privateKeyPath.Replace("~", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    if (!File.Exists(expandedKeyPath))
    {
        Pulumi.Log.Warn($"SSH private key not found at '{expandedKeyPath}'. Deployment will fail unless the key is provided.");
    }
    var privateKey = Output.CreateSecret(File.Exists(expandedKeyPath) ? File.ReadAllText(expandedKeyPath) : "");

    var conn = new ConnectionArgs
    {
        Host = piHost,
        User = piUser,
        PrivateKey = privateKey,
    };

    // Everything we publish + copy to the Pi. cli is the interactive client --
    // its binary lands on the Pi so it can be run by hand, but it is NOT run as
    // a service (as a daemon it would just print usage and exit in a restart loop).
    var services = new[] { "api", "mqtt", "cli" };
    // Subset that runs as long-lived systemd services.
    var serviceUnits = new[] { "api", "mqtt" };
    var projectMap = new Dictionary<string, string>
    {
        ["api"] = "Inferno.Api",
        ["mqtt"] = "Inferno.Mqtt",
        ["cli"] = "Inferno.Cli",
    };

    // Each service depends on its own project + Common
    var serviceDeps = new Dictionary<string, string[]>
    {
        ["api"] = ["Inferno.Api", "Inferno.Common"],
        ["mqtt"] = ["Inferno.Mqtt", "Inferno.Common"],
        ["cli"] = ["Inferno.Cli", "Inferno.Common"],
    };

    // Ensure publish directories exist so FileArchive doesn't fail during preview
    foreach (var svc in services)
    {
        Directory.CreateDirectory(Path.Combine("..", "publish", svc));
    }

    // Step 0a: Let sshd accept the env vars the Pulumi command provider passes
    // (PULUMI_COMMAND_STDOUT/STDERR). Without this, every remote command logs an
    // "Unable to set 'PULUMI_COMMAND_STDERR'" warning. AcceptEnv is additive, so
    // a drop-in is safe even though the base config already lists one of them.
    var configureSshEnv = new RemoteCommand("configure-ssh-env", new Pulumi.Command.Remote.CommandArgs
    {
        Connection = conn,
        Create =
            "echo 'AcceptEnv PULUMI_COMMAND_STDOUT PULUMI_COMMAND_STDERR' | " +
            "sudo tee /etc/ssh/sshd_config.d/50-pulumi-acceptenv.conf > /dev/null && " +
            "sudo systemctl reload ssh && echo 'sshd AcceptEnv configured'",
        Triggers = new[] { targetId },
    });

    // Step 0: Install the ASP.NET Core runtime system-wide in /opt/dotnet, so the
    // unprivileged service user can run it. Instead of piping dotnet-install.sh
    // into bash, fetch Microsoft's release metadata, download the runtime tarball
    // and check its SHA-512 before unpacking it (INF-31).
    var installDotnetScript = Scripts.InstallDotnet(dotnetRoot, dotnetChannel);
    var installDotnet = new RemoteCommand("install-dotnet", new Pulumi.Command.Remote.CommandArgs
    {
        Connection = conn,
        Create = installDotnetScript,
        // Re-run when targeting a new/rebuilt host, or when the script changes.
        Triggers = new[] { targetId, installDotnetScript },
    }, new CustomResourceOptions { DependsOn = { configureSshEnv } });

    // Step 0b: Enable the I2C + SPI kernel interfaces the API needs (MCP3008 ADC
    // over SPI, LCD over I2C), and have the firmware drive the three relay pins
    // high (= off, the relays are active-low) from power-on, before Linux or the
    // API runs (INF-11). Idempotent. A fresh Pi needs ONE reboot after this.
    var enableInterfacesScript =
        "sudo raspi-config nonint do_i2c 0 && sudo raspi-config nonint do_spi 0 && " +
        "CFG=/boot/firmware/config.txt; [ -f \"$CFG\" ] || CFG=/boot/config.txt; " +
        "grep -qxF 'gpio=21,22,23=op,dh' \"$CFG\" || " +
        "{ echo '# Inferno: relays (blower 21, auger 22, igniter 23) off from power-on' | sudo tee -a \"$CFG\" > /dev/null && " +
        "echo 'gpio=21,22,23=op,dh' | sudo tee -a \"$CFG\" > /dev/null && echo 'relay pins pinned in config.txt -- REBOOT to apply'; } && " +
        "if [ ! -e /dev/i2c-1 ] || [ ! -e /dev/spidev0.0 ]; then " +
        "echo 'i2c/spi enabled -- REBOOT REQUIRED for device nodes to appear'; " +
        "else echo 'i2c/spi enabled and device nodes present'; fi";
    var enableInterfaces = new RemoteCommand("enable-interfaces", new Pulumi.Command.Remote.CommandArgs
    {
        Connection = conn,
        Create = enableInterfacesScript,
        Triggers = new[] { targetId, enableInterfacesScript },
    }, new CustomResourceOptions { DependsOn = { configureSshEnv } });

    // Step 0c: Keep the journal across reboots, capped so it can't eat the SD card.
    // Without this the logs live in /run and every brownout reboot wipes the
    // evidence of what happened right before it.
    const string journaldConf = "[Journal]\nStorage=persistent\nSystemMaxUse=64M\nSystemKeepFree=1G\nMaxRetentionSec=1month\n";
    var persistentJournal = new RemoteCommand("persistent-journal", new Pulumi.Command.Remote.CommandArgs
    {
        Connection = conn,
        Create =
            "sudo mkdir -p /etc/systemd/journald.conf.d /var/log/journal && " +
            $"printf '{journaldConf}' | sudo tee /etc/systemd/journald.conf.d/50-inferno.conf > /dev/null && " +
            "sudo systemd-tmpfiles --create --prefix /var/log/journal && " +
            "sudo systemctl restart systemd-journald && sudo journalctl --flush && echo 'journald persistent'",
        Triggers = new[] { targetId, journaldConf },
    }, new CustomResourceOptions { DependsOn = { configureSshEnv } });

    // Step 0d: Cut down SD-card writes (INF-16). The card has corrupted twice after
    // power loss; fewer writes means fewer half-written blocks when it happens.
    var sdHardeningScript = Scripts.SdHardening();
    var sdHardening = new RemoteCommand("sd-hardening", new Pulumi.Command.Remote.CommandArgs
    {
        Connection = conn,
        Create = sdHardeningScript,
        Triggers = new[] { targetId, sdHardeningScript },
    }, new CustomResourceOptions { DependsOn = { configureSshEnv } });

    // Step 0e: The unprivileged service user, with only the hardware groups it
    // needs (INF-28), and the app root the deploy user writes releases into.
    var serviceUserScript =
        $"id -u {serviceUser} >/dev/null 2>&1 || sudo useradd --system --no-create-home --shell /usr/sbin/nologin {serviceUser}; " +
        $"for g in gpio spi i2c video; do getent group $g >/dev/null && sudo usermod -aG $g {serviceUser}; done; " +
        $"sudo install -d -o {piUser} -g {piUser} -m 0755 {appRoot} {appRoot}/releases && " +
        $"echo \"service user: $(id {serviceUser})\"";
    var createServiceUser = new RemoteCommand("service-user", new Pulumi.Command.Remote.CommandArgs
    {
        Connection = conn,
        Create = serviceUserScript,
        Triggers = new[] { targetId, serviceUserScript },
    }, new CustomResourceOptions { DependsOn = { configureSshEnv } });

    // Step 0f: MQTT settings in a root-only file, read by systemd as the unit
    // starts. The content goes over stdin, so it's never on a command line, in a
    // log, or in the unit file (INF-15).
    var mqttEnv = Output.Tuple(mqttPassword, Output.Create(mqttBrokerAddress), Output.Create(mqttUsername))
        .Apply(t => $"MQTT_BROKER_ADDRESS={t.Item2}\nMQTT_USERNAME={t.Item3}\nMQTT_PASSWORD={t.Item1}\n");
    var mqttEnvHash = mqttEnv.Apply(Scripts.Sha256);
    var writeMqttEnv = new RemoteCommand("mqtt-env", new Pulumi.Command.Remote.CommandArgs
    {
        Connection = conn,
        Create = "sudo install -d -m 0755 /etc/inferno && sudo sh -c 'umask 077; cat > /etc/inferno/mqtt.env' && echo 'mqtt.env written'",
        Stdin = Output.CreateSecret(mqttEnv),
        Triggers = new Input<object>[] { targetId, Output.CreateSecret(mqttEnvHash).Apply(h => (object)h) },
    }, new CustomResourceOptions { DependsOn = { configureSshEnv } });

    // Step 1: Publish each project, triggered by its own source hash. Chain them so
    // they run one at a time: every service references Inferno.Common, so parallel
    // `dotnet publish` runs would rebuild Common concurrently and collide on its
    // obj/bin outputs (MSBuild file locks). DependsOn on the previous publish
    // serializes them and removes the contention.
    var publishOps = new Dictionary<string, LocalCommand>();
    var sourceHashes = new Dictionary<string, string>();
    LocalCommand? previousPublish = null;
    foreach (var svc in services)
    {
        var hash = SourceHash.Compute("..", serviceDeps[svc]);
        sourceHashes[svc] = hash;
        var publishOpts = new CustomResourceOptions();
        if (previousPublish != null)
        {
            publishOpts.DependsOn.Add(previousPublish);
        }
        publishOps[svc] = new LocalCommand($"publish-{svc}", new Pulumi.Command.Local.CommandArgs
        {
            // The app targets .NET 10; the Deployments runner image may only have an
            // older SDK (this project itself stays on net8.0 for that reason), so
            // fetch a .NET 10 SDK next to it when it's missing. Publishing for the
            // Pi's runtime identifier leaves out the Windows/macOS native files
            // (INF-31). Framework-dependent: the runtime comes from /opt/dotnet.
            Create = Scripts.LocalPublish(projectMap[svc], svc, piRuntime, dotnetChannel),
            Triggers = new[] { hash, piRuntime },
        }, publishOpts);
        previousPublish = publishOps[svc];
    }

    // Step 2: Copy each build into its own release directory. Nothing live is
    // touched yet: the running service keeps its files until the switch below.
    var copyOps = new Dictionary<string, CopyToRemote>();
    var releaseDirs = new Dictionary<string, string>();
    foreach (var svc in services)
    {
        var release = $"{svc}-{sourceHashes[svc][..12].ToLowerInvariant()}";
        // CopyToRemote puts the source directory (publish/<svc>) inside RemotePath.
        releaseDirs[svc] = $"{appRoot}/releases/{release}/{svc}";
        copyOps[svc] = new CopyToRemote($"copy-{svc}", new CopyToRemoteArgs
        {
            Connection = conn,
            Source = new FileArchive($"../publish/{svc}"),
            RemotePath = $"{appRoot}/releases/{release}",
            // Re-copy when the target host changes so a rebuilt Pi gets the
            // artifacts back.
            Triggers = new object[] { targetId },
        }, new CustomResourceOptions
        {
            DependsOn = { publishOps[svc], installDotnet, enableInterfaces, createServiceUser },
        });
    }

    string BuildServiceUnit(string name, string workDir, string dllPath, string? afterService, string extra)
    {
        var after = afterService != null ? $"network.target {afterService}" : "network.target";
        return
            "[Unit]\n" +
            $"Description=Inferno {name} Service\n" +
            $"After={after}\n" +
            "\n" +
            "[Service]\n" +
            $"Environment=DOTNET_ROOT={dotnetRoot}\n" +
            $"Environment=PATH={dotnetRoot}:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin\n" +
            extra +
            $"WorkingDirectory={workDir}\n" +
            $"ExecStart={dotnetRoot}/dotnet {dllPath}\n" +
            "Restart=always\n" +
            "RestartSec=5\n" +
            $"User={serviceUser}\n" +
            $"Group={serviceUser}\n" +
            // Sandboxing (INF-28). Devices stay visible on purpose: the API needs
            // /dev/gpiomem, /dev/spidev0.0 and /dev/i2c-1, and the bridge runs
            // vcgencmd (/dev/vchiq). Group membership is what grants them.
            "NoNewPrivileges=yes\n" +
            "ProtectSystem=strict\n" +
            "ProtectHome=yes\n" +
            "PrivateTmp=yes\n" +
            "ProtectKernelModules=yes\n" +
            "ProtectControlGroups=yes\n" +
            "RestrictSUIDSGID=yes\n" +
            "LockPersonality=yes\n" +
            "\n" +
            "[Install]\n" +
            "WantedBy=multi-user.target\n";
    }

    // Step 3: Install/update systemd unit files (runs once, updates when unit content changes)
    var unitFiles = new Dictionary<string, string>();
    foreach (var svc in serviceUnits)
    {
        var project = projectMap[svc];
        var workDir = $"{appRoot}/{svc}";
        var dllPath = $"{workDir}/{project}.dll";

        string? afterService = null;
        var extra = "";
        if (svc == "mqtt")
        {
            afterService = "inferno-api.service";
            extra = "EnvironmentFile=/etc/inferno/mqtt.env\n";
        }

        unitFiles[svc] = BuildServiceUnit(svc.ToUpper(), workDir, dllPath, afterService, extra);
    }

    var installUnits = new List<string>();
    foreach (var svc in serviceUnits)
    {
        var escapedUnit = unitFiles[svc].Replace("'", "'\\''");
        installUnits.Add($"printf '%s' '{escapedUnit}' | sudo tee /etc/systemd/system/inferno-{svc}.service > /dev/null");
    }
    installUnits.Add("sudo systemctl daemon-reload");

    var setupServices = new RemoteCommand("setup-services", new Pulumi.Command.Remote.CommandArgs
    {
        Connection = conn,
        Create = string.Join(" && ", installUnits),
        // Re-run when unit file content changes or the target host changes.
        Triggers = unitFiles.Values.Append(targetId).ToArray(),
    }, new CustomResourceOptions { DependsOn = { configureSshEnv, createServiceUser, writeMqttEnv } });

    // Step 4: Switch each service to its new release and restart it. The API's
    // switch waits for the smoker to be idle first (INF-5): a restart mid-cook used
    // to kill the blower on a lit firepot. The switch itself is an atomic symlink
    // rename after a sync, so a power cut mid-deploy leaves either the old build or
    // the new one, never half of each (INF-17).
    foreach (var svc in services)
    {
        bool isUnit = serviceUnits.Contains(svc);
        var script = Scripts.Activate(appRoot, svc, releaseDirs[svc],
            restartUnit: isUnit ? $"inferno-{svc}" : null,
            guardMinutes: svc == "api" ? guardMaxWaitMinutes : 0);

        var deps = new List<Resource> { copyOps[svc], setupServices };
        if (svc == "mqtt") deps.Add(writeMqttEnv);

        new RemoteCommand(isUnit ? $"restart-{svc}" : $"activate-{svc}", new Pulumi.Command.Remote.CommandArgs
        {
            Connection = conn,
            Create = script,
            // Re-run when the service's build changes, the unit or its settings
            // change, or the target host changes. (Keying on copyOps[svc].Id never
            // fired: CopyToRemote keeps a stable Id across re-copies.)
            Triggers = new Input<object>[]
            {
                sourceHashes[svc],
                targetId,
                script,
                isUnit ? unitFiles[svc] : "",
                (svc == "mqtt" ? Output.CreateSecret(mqttEnvHash) : Output.Create("")).Apply(h => (object)h),
            },
        }, new CustomResourceOptions { DependsOn = deps.ToArray() });
    }

    return new Dictionary<string, object?>
    {
        ["piHost"] = piHost,
        ["appRoot"] = appRoot,
        ["services"] = services,
        ["releases"] = releaseDirs,
    };
});

static class Scripts
{
    public static string Sha256(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>
    /// Installs the latest ASP.NET Core runtime for <paramref name="channel"/> into
    /// <paramref name="root"/>, verifying the tarball's SHA-512 from Microsoft's
    /// release metadata. Skips the download when that version is already there.
    /// </summary>
    public static string InstallDotnet(string root, string channel) =>
        "set -e; " +
        "case \"$(uname -m)\" in aarch64) RID=linux-arm64;; armv7l|armv6l) RID=linux-arm;; *) echo \"unsupported arch $(uname -m)\"; exit 1;; esac; " +
        $"META=$(curl -fsSL https://builds.dotnet.microsoft.com/dotnet/release-metadata/{channel}/releases.json); " +
        "set -- $(printf '%s' \"$META\" | python3 -c '" +
        "import json,sys; rid=sys.argv[1]; d=json.load(sys.stdin); r=d[\"releases\"][0][\"aspnetcore-runtime\"]; " +
        "f=[x for x in r[\"files\"] if x[\"rid\"]==rid and x[\"name\"].endswith(\".tar.gz\")][0]; print(r[\"version\"], f[\"url\"], f[\"hash\"])' \"$RID\"); " +
        "VER=$1; URL=$2; HASH=$3; [ -n \"$HASH\" ] || { echo 'no runtime found in release metadata'; exit 1; }; " +
        $"if [ -d {root}/shared/Microsoft.AspNetCore.App/$VER ]; then echo \"aspnetcore $VER already installed\"; exit 0; fi; " +
        "TMP=$(mktemp); trap 'rm -f $TMP' EXIT; " +
        "curl -fsSL -o \"$TMP\" \"$URL\"; " +
        "echo \"$HASH  $TMP\" | sha512sum -c --quiet -; " +
        $"sudo install -d -m 0755 {root}; sudo tar -xzf \"$TMP\" -C {root}; " +
        $"echo \"installed aspnetcore $VER ($RID): $({root}/dotnet --list-runtimes | tr '\\n' ';')\"";

    /// <summary>Idempotent SD-card write reduction (INF-16).</summary>
    public static string SdHardening() =>
        "set -e; " +
        // Swap on an SD card is constant small writes. The Pi 3's 1 GB is plenty here.
        "if systemctl list-unit-files dphys-swapfile.service >/dev/null 2>&1; then sudo dphys-swapfile swapoff || true; sudo systemctl disable --now dphys-swapfile || true; fi; " +
        "sudo swapoff -a || true; " +
        // Daily package-index and man-db rebuilds rewrite tens of MB for nothing.
        "sudo systemctl mask --now apt-daily.timer apt-daily-upgrade.timer man-db.timer 2>/dev/null || true; " +
        // noatime: reads stop causing writes. Only touches the root (/) entry.
        "if ! awk '$2==\"/\"{print $4}' /etc/fstab | grep -q noatime; then " +
        "sudo sed -i -E '/^[^#]\\S+\\s+\\/\\s/ s/(\\s+\\S+\\s+)defaults/\\1defaults,noatime/' /etc/fstab; fi; " +
        // /tmp in RAM.
        "if ! grep -qE '^\\S+\\s+/tmp\\s' /etc/fstab; then echo 'tmpfs /tmp tmpfs defaults,noatime,nosuid,nodev,size=64m 0 0' | sudo tee -a /etc/fstab > /dev/null; fi; " +
        "echo \"sd-hardening: swap $(swapon --show --noheadings | wc -l) devices; root opts $(awk '$2==\"/\"{print $4}' /etc/fstab) (noatime and /tmp apply after reboot)\"";

    /// <summary>Publishes a project, fetching a .NET <paramref name="channel"/> SDK if the runner lacks one.</summary>
    public static string LocalPublish(string project, string svc, string rid, string channel) =>
        "set -e; DOTNET=dotnet; " +
        $"if ! dotnet --list-sdks 2>/dev/null | grep -q '^{channel.Split('.')[0]}\\.'; then " +
        $"DIR=$HOME/.dotnet-sdk-{channel}; " +
        $"if [ ! -x $DIR/dotnet ]; then curl -fsSL -o /tmp/dotnet-install.sh https://dot.net/v1/dotnet-install.sh && bash /tmp/dotnet-install.sh --channel {channel} --install-dir $DIR; fi; " +
        "DOTNET=$DIR/dotnet; fi; " +
        $"rm -rf ../publish/{svc} && " +
        $"$DOTNET publish ../{project} -c Release -r {rid} --self-contained false -o ../publish/{svc}";

    /// <summary>
    /// Points <c>appRoot/svc</c> at <paramref name="releaseDir"/> and restarts the
    /// unit. With a guard, first waits for the smoker to be idle; if it never is,
    /// fails the deploy rather than restart under a fire.
    /// </summary>
    public static string Activate(string appRoot, string svc, string releaseDir, string? restartUnit, int guardMinutes)
    {
        var sb = new StringBuilder("set -e; ");
        if (guardMinutes > 0)
        {
            sb.Append(
                $"DEADLINE=$(( $(date +%s) + {guardMinutes} * 60 )); " +
                "while :; do " +
                "MODE=$(curl -fsS --max-time 3 http://127.0.0.1:5000/api/mode 2>/dev/null | tr -d '\"' || true); " +
                "case \"$MODE\" in Smoke|Hold|Sear|Shutdown|Error) ;; *) break;; esac; " +
                "if [ $(date +%s) -ge $DEADLINE ]; then " +
                $"echo \"deploy guard: smoker still in $MODE after {guardMinutes} min; not restarting the API\" >&2; exit 1; fi; " +
                "echo \"deploy guard: smoker is in $MODE; waiting\"; sleep 30; " +
                "done; ");
        }
        sb.Append(
            $"test -d {releaseDir}; sync; " +
            $"ln -sfn {releaseDir} {appRoot}/{svc}.next && mv -Tf {appRoot}/{svc}.next {appRoot}/{svc} && sync; ");
        if (restartUnit is not null)
        {
            sb.Append($"sudo systemctl enable {restartUnit} && sudo systemctl restart {restartUnit}; ");
        }
        // Keep the live release and the one before it.
        sb.Append(
            $"cd {appRoot}/releases && ls -1dt {svc}-*/ 2>/dev/null | tail -n +3 | " +
            $"while read d; do [ \"$(readlink -f {appRoot}/{svc})\" = \"$(readlink -f \"$d\")/{svc}\" ] || rm -rf \"$d\"; done; " +
            $"echo \"{svc} -> $(readlink {appRoot}/{svc})\"");
        return sb.ToString();
    }
}

static class SourceHash
{
    public static string Compute(string rootDir, string[] projectDirs)
    {
        var files = projectDirs
            .SelectMany(proj => Directory.EnumerateFiles(
                Path.Combine(rootDir, proj), "*.*", SearchOption.AllDirectories))
            // appsettings*.json too: a config-only change has to deploy (INF-31).
            .Where(f => f.EndsWith(".cs") || f.EndsWith(".csproj") ||
                        (Path.GetFileName(f).StartsWith("appsettings") && f.EndsWith(".json")))
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                     && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .OrderBy(f => f, StringComparer.Ordinal);

        using var sha = SHA256.Create();
        foreach (var file in files)
        {
            // Hash the path too, so renaming or moving a file changes the hash.
            var name = Encoding.UTF8.GetBytes(Path.GetRelativePath(rootDir, file).Replace('\\', '/'));
            sha.TransformBlock(name, 0, name.Length, null, 0);
            var bytes = File.ReadAllBytes(file);
            sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
        }
        sha.TransformFinalBlock([], 0, 0);
        return Convert.ToHexString(sha.Hash!);
    }
}

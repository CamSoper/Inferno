# Inferno
Wood pellet smoker powered by .NET 10 and Raspberry Pi 3.

* See the [photo album](https://1drv.ms/u/s!Ag9fVAifJI6dsrwlhf-iGDwD4qkaxw?e=BbMc6f)!
* See it [featured on an episode of On .NET](https://www.youtube.com/watch?v=4kJGRuXZ4kg)! This is a short overview and discussion.
* See me [demo the smoker on the stream I co-host, The DotNet Docs](https://www.youtube.com/watch?v=Ps3bHwY8dSg)! This is a more in-depth review of some of the code along with a live demo.

## How it feeds the fire

[![Watch on YouTube: how Inferno feeds the fire](docs/media/how-inferno-feeds-the-fire.jpg)](https://youtu.be/5kpliJU6tfE)

A 5-minute narrated explainer on YouTube (click the image to watch; it has captions and chapters). It covers how the auger feeds pellets to the fire, the factory Traeger controller's fixed on/off timer, the PID loop Inferno uses in Hold mode, and the guard rails around it.

## Inferno.Api

This is the core functionality. It exposes all functionality as a web API. I run it on http://localhost:5000 and control it via a variety of tools. The PID algorithm, fire minder, and display logic all reside here.

## Inferno.Cli

A command-line interface for the API, run on the Pi over SSH (the API only listens on localhost).

## Inferno.Common

Class library shared between projects.

## Inferno.Mqtt

Service that polls Inferno.Api, relaying commands and statuses to/from an MQTT broker. I surface this in a Home Assistant dashboard for UI.

## Inferno.Deploy

Pulumi infrastructure-as-code project for deploying to the Pi.

### Deploy credentials

Pushing a `v*` tag runs `.github/workflows/deploy.yml`, which asks Pulumi Deployments for an `update` of `inferno-deploy/main`.
The deploy steps get their Pulumi token by OIDC
(`.github/scripts/pulumi-oidc-token.sh`), not from a stored secret: any workflow
pushed on any branch could read a repo secret before a merge. One-time setup in
Pulumi Cloud (CamSoper-org admin), on the org's GitHub OIDC issuer (URL
`https://token.actions.githubusercontent.com`; Settings, Access management, OIDC
issuers): an **Allow** policy, token type **Personal**, scope `user:CamSoper`,
with all of these rules:

| Claim | Value |
|---|---|
| `aud` | `urn:pulumi:org:CamSoper-org` |
| `sub` | `repo:CamSoper*/Inferno*` |
| `repository` | `CamSoper/Inferno` |
| `job_workflow_ref` | `CamSoper/Inferno/.github/workflows/deploy.yml@refs/tags/v*` |
| `workflow_ref` | `CamSoper/Inferno/.github/workflows/deploy.yml@refs/tags/v*` |
| `ref` | `refs/tags/v*` |

The tag rules are the pin: a branch run, a dispatch or a PR gets nothing. Never give the workflow a `workflow_call` or `pull_request_target` trigger. Until the policy exists, the job falls back to the old
`PULUMI_ACCESS_TOKEN` repo secret with a warning. Once a deploy logs "Got a
Pulumi token by OIDC", delete that secret and revoke its Pulumi token; from then
on a refused exchange fails the job.

## Inferno.Tests

xUnit test project for core logic (PID, RTD, fire monitoring, preheat detection, etc.).

## Hardware

The grill itself is a Traeger Junior Elite 20. The custom hardware is comprised of a Raspberry Pi 3, some relays for controlling the 110V circuits, a 20x4 LCD display, a MCP3008 analog to digital converter.
 
![Raspberry Pi and components](Hardware/Images/Inferno_bb.png)

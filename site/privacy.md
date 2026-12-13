---
title: Privacy Policy
description: How the Phleet website and the Phleet iOS app handle your data. Phleet is self-hosted and collects no telemetry, analytics or crash data.
---

# Privacy Policy

_Last updated: December 13, 2026_

This policy covers the website at **phleet.org** and the **Phleet iOS app** (source:
[anurmatov/phleet-ios](https://github.com/anurmatov/phleet-ios)).

Phleet is open-source software that you run on your own server. The Phleet project does not operate
your server and does not receive what you send to it.

## The short version

- The app and the website contain no analytics, telemetry, advertising, tracking or crash reporting.
- The app connects only to the server address you set up, over HTTPS. No server run by the Phleet
  project is involved.
- Whoever runs that server (you, or your organization) decides what it stores, for how long, and which
  AI providers and other services it passes data to.

## The Phleet iOS app

### Where your data goes

The app connects directly only to the HTTPS address in the setup code you scan. Your conversations,
attachments, agent and workflow actions, and your device's sign-in all go to that server, never to
the Phleet project.

Your server may pass what you send onward, as its operator configured it. For example, an agent that
uses a cloud AI model (such as Anthropic, OpenAI or Google) sends conversation content to that
provider, and integrations such as Telegram or GitHub receive what agents send them. Those providers'
own terms and privacy policies apply to that processing.

### What the app keeps on your phone

- **Keychain:** your server's address and the device credential the setup code produces, including
  an access-proxy token if your setup code has one. They are stored with Apple's
  `AfterFirstUnlockThisDeviceOnly` protection, so they are not synced to iCloud and not restored to
  another device.
- **App preferences:** a few settings and counters. These never include a credential or anything you
  wrote.

### Permissions

All of these are optional, and iOS asks you before the app can use them.

- **Camera:** to scan the setup QR code, and to take a photo when you choose to attach one. Photos you
  pick from your library go through Apple's photo picker, which gives the app only the photos you
  select.
- **Face ID / Touch ID:** to confirm sensitive actions on your device. iOS performs the check; the app
  never receives biometric data.
- **Notifications:** if you allow them, the app sends the push token Apple issues for your device to
  your server to register it. Whether the server accepts the token and sends notifications depends on
  whether its operator has turned push notifications on. Notifications travel through Apple Push
  Notification service and carry only names and identifiers, such as an agent or workflow name, never
  the text of a message, comment or result.

### Removing access

Remove the phone under **Credentials → Devices** on your dashboard to revoke its access on the server.
You can also turn notifications off in the iOS Settings app at any time.

## The website

phleet.org is a static documentation site. It uses no cookies, analytics or third-party scripts. The
web server keeps standard access logs (IP address, requested page, time and browser type) to operate
and protect the site. Links to GitHub take you to GitHub, whose own privacy policy applies there.

## Children

Phleet is a tool for running software agents and is not directed at children.

## Changes

If this policy changes, the new version is published on this page with a new date.

## Contact

Questions about privacy: open an issue at
[github.com/anurmatov/phleet/issues](https://github.com/anurmatov/phleet/issues).

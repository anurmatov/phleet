package phleet

import "embed"

// Embedded deployment templates and init scripts. Single source of truth shared by
// the repository and the standalone phleet CLI binary.
//
//go:embed docker-compose.example.yml seed.example.json
//go:embed deploy/comms-mysql-init/* deploy/comms-seaweedfs/* deploy/comms-minio-init/* deploy/fleet-share/*
var Assets embed.FS

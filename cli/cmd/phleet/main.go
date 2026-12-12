package main

import (
	"os"

	"github.com/anurmatov/phleet/cli/internal/app"
)

// version is overridden at release build time via -ldflags "-X main.version=vX.Y.Z".
var version = "dev"

func main() {
	os.Exit(app.NewDefault(version).Run(os.Args[1:]))
}

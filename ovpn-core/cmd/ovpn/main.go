package main

import (
	"context"
	"fmt"
	"net"
	"os"
	"os/signal"
	"syscall"

	"github.com/galang-rs/ovpn/pkg/config"
	"github.com/galang-rs/ovpn/pkg/tunnel"
)

func main() {
	// 1. Load configuration from .ovpn file
	configFile := "config.ovpn"
	if len(os.Args) > 1 {
		configFile = os.Args[1]
	}

	if _, err := os.Stat(configFile); os.IsNotExist(err) {
		fmt.Printf("Error: %s not found.\n", configFile)
		fmt.Println("Usage: ovpn [config.ovpn]")
		os.Exit(1)
	}

	cfg := config.NewConfig(config.WithConfigFile(configFile))

	// 2. Print connection info
	opts := cfg.OpenVPNOptions()
	remote := cfg.Remote()
	fmt.Printf("Remote:   %s (%s)\n", remote.Endpoint, remote.Protocol)
	fmt.Printf("Cipher:   %s\n", opts.Cipher)
	fmt.Printf("Auth:     %s\n", opts.Auth)
	if opts.Username != "" {
		fmt.Printf("User:     %s\n", opts.Username)
	}

	// 3. Start VPN tunnel
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()

	dialer := &net.Dialer{}

	fmt.Println("\nStarting VPN tunnel...")
	tun, err := tunnel.Start(ctx, dialer, cfg)
	if err != nil {
		fmt.Printf("Failed to start VPN: %v\n", err)
		os.Exit(1)
	}
	defer tun.Close()

	// 4. Print tunnel info
	ti := tun.TunnelInfo()
	fmt.Printf("\n✓ VPN Connected!\n")
	fmt.Printf("  Tunnel IP:  %s\n", ti.IP)
	fmt.Printf("  Gateway:    %s\n", ti.GW)
	if ti.IPv6 != "" {
		fmt.Printf("  IPv6:       %s/%s\n", ti.IPv6, ti.IPv6NetMask)
	}
	if ti.MTU > 0 {
		fmt.Printf("  MTU:        %d\n", ti.MTU)
	}
	fmt.Println("\nPress Ctrl+C to disconnect.")

	// 5. Handle termination
	sigCh := make(chan os.Signal, 1)
	signal.Notify(sigCh, os.Interrupt, syscall.SIGTERM)

	select {
	case <-sigCh:
		fmt.Println("\nDisconnecting...")
	case <-tun.Hangup:
		fmt.Println("\nConnection closed by remote.")
	}
}

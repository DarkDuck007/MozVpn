package main

import (
	"context"
	"flag"
	"fmt"
	"os"
	"os/signal"
	runtimeDebug "runtime/debug"
	"syscall"
	"time"

	box "github.com/sagernet/sing-box"
	"github.com/sagernet/sing-box/adapter/certificate"
	"github.com/sagernet/sing-box/adapter/endpoint"
	"github.com/sagernet/sing-box/adapter/inbound"
	"github.com/sagernet/sing-box/adapter/outbound"
	"github.com/sagernet/sing-box/adapter/service"
	C "github.com/sagernet/sing-box/constant"
	"github.com/sagernet/sing-box/dns"
	"github.com/sagernet/sing-box/dns/transport"
	"github.com/sagernet/sing-box/dns/transport/local"
	"github.com/sagernet/sing-box/log"
	"github.com/sagernet/sing-box/option"
	"github.com/sagernet/sing-box/protocol/block"
	"github.com/sagernet/sing-box/protocol/direct"
	"github.com/sagernet/sing-box/protocol/http"
	"github.com/sagernet/sing-box/protocol/socks"
	"github.com/sagernet/sing-box/protocol/tun"
	"github.com/sagernet/sing-box/protocol/vless"
	E "github.com/sagernet/sing/common/exceptions"
	"github.com/sagernet/sing/common/json"
	singService "github.com/sagernet/sing/service"
)

func minimalContext(ctx context.Context) context.Context {
	inbounds := inbound.NewRegistry()
	tun.RegisterInbound(inbounds)
	direct.RegisterInbound(inbounds)
	socks.RegisterInbound(inbounds)
	http.RegisterInbound(inbounds)

	outbounds := outbound.NewRegistry()
	direct.RegisterOutbound(outbounds)
	block.RegisterOutbound(outbounds)
	socks.RegisterOutbound(outbounds)
	vless.RegisterOutbound(outbounds)

	endpoints := endpoint.NewRegistry()

	dnsTransports := dns.NewTransportRegistry()
	transport.RegisterUDP(dnsTransports)
	transport.RegisterTCP(dnsTransports)
	transport.RegisterTLS(dnsTransports)
	transport.RegisterHTTPS(dnsTransports)
	local.RegisterTransport(dnsTransports)

	services := service.NewRegistry()
	certProviders := certificate.NewRegistry()

	return box.Context(ctx, inbounds, outbounds, endpoints, dnsTransports, services, certProviders)
}

func loadConfig(ctx context.Context, path string) (option.Options, error) {
	content, err := os.ReadFile(path)
	if err != nil {
		return option.Options{}, E.Cause(err, "read config at ", path)
	}
	options, err := json.UnmarshalExtendedContext[option.Options](ctx, content)
	if err != nil {
		return option.Options{}, E.Cause(err, "decode config at ", path)
	}
	return options, nil
}

func runConfig(path string, checkOnly bool) error {
	baseCtx := minimalContext(context.Background())
	options, err := loadConfig(baseCtx, path)
	if err != nil {
		return err
	}

	ctx, cancel := context.WithCancel(singService.ExtendContext(baseCtx))
	instance, err := box.New(box.Options{
		Context: ctx,
		Options: options,
	})
	if err != nil {
		cancel()
		return E.Cause(err, "create service")
	}

	if checkOnly {
		cancel()
		_ = instance.Close()
		return nil
	}

	osSignals := make(chan os.Signal, 1)
	signal.Notify(osSignals, os.Interrupt, syscall.SIGTERM)
	defer signal.Stop(osSignals)

	err = instance.Start()
	if err != nil {
		cancel()
		_ = instance.Close()
		return E.Cause(err, "start service")
	}
	runtimeDebug.FreeOSMemory()

	<-osSignals
	cancel()

	done := make(chan struct{})
	go func() {
		select {
		case <-done:
		case <-time.After(C.FatalStopTimeout):
			log.Fatal("sing-box did not close!")
		}
	}()
	err = instance.Close()
	close(done)
	if err != nil {
		log.Error(E.Cause(err, "sing-box did not close properly"))
	}
	return nil
}

func main() {
	if len(os.Args) < 2 {
		fmt.Fprintf(os.Stderr, "usage: sing-box <run|check|version> [-c config.json]\n")
		os.Exit(2)
	}

	cmd := os.Args[1]
	switch cmd {
	case "version":
		fmt.Printf("sing-box-lite version %s (moz minimal: tun,direct,socks,http,vless)\n", C.Version)
		return
	case "run", "check":
		fs := flag.NewFlagSet(cmd, flag.ExitOnError)
		configPath := fs.String("c", "config.json", "configuration file path")
		_ = fs.Parse(os.Args[2:])
		if err := runConfig(*configPath, cmd == "check"); err != nil {
			log.Fatal(err)
		}
	default:
		fmt.Fprintf(os.Stderr, "unknown command: %s\n", cmd)
		os.Exit(2)
	}
}

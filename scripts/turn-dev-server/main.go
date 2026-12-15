// Development-only TURN relay for BeamDesk acceptance runs. It validates the
// same time-limited HMAC-SHA1 credentials as CoTURN's use-auth-secret mode, so
// the portal's real credential path is exercised. Not for production use.
package main

import (
	"flag"
	"fmt"
	"log"
	"net"
	"os"
	"os/signal"
	"sync/atomic"
	"syscall"

	"github.com/pion/logging"
	"github.com/pion/turn/v4"
)

func main() {
	publicIP := flag.String("public-ip", "", "IP address advertised in relay candidates (required)")
	port := flag.Int("port", 3478, "UDP listen port")
	realm := flag.String("realm", "beamdesk.dev", "TURN realm")
	flag.Parse()
	secret := os.Getenv("BEAMDESK_TURN_SHARED_SECRET")
	if *publicIP == "" || secret == "" {
		log.Fatal("set -public-ip and BEAMDESK_TURN_SHARED_SECRET")
	}

	conn, err := net.ListenPacket("udp4", fmt.Sprintf("0.0.0.0:%d", *port))
	if err != nil {
		log.Fatal(err)
	}
	restAuth := turn.LongTermTURNRESTAuthHandler(secret, logging.NewDefaultLoggerFactory().NewLogger("turn"))
	var accepted, rejected atomic.Int64
	server, err := turn.NewServer(turn.ServerConfig{
		Realm: *realm,
		AuthHandler: func(username, realm string, src net.Addr) ([]byte, bool) {
			key, ok := restAuth(username, realm, src)
			if ok {
				log.Printf("auth ok user=%s from=%s (accepted=%d)", username, src, accepted.Add(1))
			} else {
				log.Printf("auth REJECTED user=%s from=%s (rejected=%d)", username, src, rejected.Add(1))
			}
			return key, ok
		},
		PacketConnConfigs: []turn.PacketConnConfig{{
			PacketConn: conn,
			RelayAddressGenerator: &turn.RelayAddressGeneratorStatic{
				RelayAddress: net.ParseIP(*publicIP),
				Address:      "0.0.0.0",
			},
		}},
	})
	if err != nil {
		log.Fatal(err)
	}
	log.Printf("BeamDesk dev TURN listening on udp/%d, relay address %s", *port, *publicIP)
	stop := make(chan os.Signal, 1)
	signal.Notify(stop, syscall.SIGINT, syscall.SIGTERM)
	<-stop
	_ = server.Close()
}

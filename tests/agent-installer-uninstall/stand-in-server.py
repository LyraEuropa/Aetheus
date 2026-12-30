# SPDX-License-Identifier: EUPL-1.2
# Stand-in for the Aetheus API, for the two questions the installer asks before it starts: is it there, and is the token good.
from http.server import BaseHTTPRequestHandler, HTTPServer


class Handler(BaseHTTPRequestHandler):
    def answer(self, status):
        self.send_response(status)
        self.send_header("Content-Length", "0")
        self.end_headers()

    def do_GET(self):
        self.answer(200 if self.path == "/health/live" else 404)

    def do_POST(self):
        self.rfile.read(int(self.headers.get("Content-Length", "0")))
        self.answer(204)

    def log_message(self, *_):
        pass


HTTPServer(("0.0.0.0", 18080), Handler).serve_forever()

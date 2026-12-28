# Linkflow

Linkflow is my first official GitHub project after my fifth semester, when I studied data structures.

I started with a question. If I have a 50 Mbps connection and another one that gives me 5 Mbps, why should the second one sit idle while I download a large file?

My first thought was to give each connection half the file. But then the faster one would spend most of its time waiting. A queue made more sense. Give each connection a small piece, then let whichever one finishes first take the next piece.

That's the idea behind Linkflow, a Windows download manager for direct HTTP and HTTPS links.
